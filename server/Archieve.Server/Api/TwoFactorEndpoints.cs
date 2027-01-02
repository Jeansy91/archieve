using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

public record TwoFactorState(bool Enabled, int RecoveryCodesLeft);
public record TwoFactorSecret(string Secret, string Uri);
public record TwoFactorSetup(string? Password, string? Secret, string? Code);
public record TwoFactorConfirmation(string? Password, string? Code);
public record RecoveryCodeList(string[] RecoveryCodes);

/// <summary>Two-factor sign-in of the own account, and an admin turning it off for somebody else.</summary>
public static class TwoFactorEndpoints
{
    public const string WrongCode =
        "Der Code stimmt nicht oder wurde schon benutzt. Warte auf den nächsten und versuche es noch einmal.";
    public const string Locked = "Zu viele falsche Codes. Warte 15 Minuten oder nimm einen Wiederherstellungscode.";

    public const string WrongPassword = "Das aktuelle Passwort ist falsch.";
    private const string AlreadyOn = "Die Zwei-Faktor-Anmeldung ist schon eingeschaltet.";
    private const string NotOn = "Die Zwei-Faktor-Anmeldung ist nicht eingeschaltet.";

    public static void Map(RouteGroupBuilder api)
    {
        var own = api.MapGroup("/account/two-factor").RequireAuthorization();
        own.MapGet("", GetState);
        own.MapPost("/secret", CreateSecret);
        own.MapPut("", Enable).RequireRateLimiting(AccountEndpoints.RateLimit);
        own.MapPost("/recovery-codes", NewRecoveryCodes).RequireRateLimiting(AccountEndpoints.RateLimit);
        own.MapPost("/disable", Disable).RequireRateLimiting(AccountEndpoints.RateLimit);
        api.MapDelete("/users/{id:guid}/two-factor", Reset).RequireAuthorization(SessionAuth.AdminPolicy);
    }

    private static async Task<IResult> GetState(ClaimsPrincipal principal, ArchieveDb db)
    {
        var id = SessionAuth.UserId(principal);
        var enabled = await db.Users.AnyAsync(u => u.Id == id && u.TotpSecret != null);
        return Results.Ok(new TwoFactorState(enabled, await db.RecoveryCodes.CountAsync(c => c.UserId == id)));
    }

    private static async Task<IResult> CreateSecret(ClaimsPrincipal principal, ArchieveDb db)
    {
        var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
        if (user is null)
            return Results.Unauthorized();
        var secret = TwoFactor.CreateSecret();
        var uri = $"otpauth://totp/Archieve:{Uri.EscapeDataString(user.Name)}?secret={secret}&issuer=Archieve";
        return Results.Ok(new TwoFactorSecret(secret, uri));
    }

    // Wrong input is 400 here, because the web UI signs out on 401.
    private static async Task<IResult> Enable(
        TwoFactorSetup body, ClaimsPrincipal principal, ArchieveDb db, IPasswordHasher<User> hasher,
        TwoFactor twoFactor, TimeProvider time)
    {
        if (Totp.DecodeSecret(body.Secret) is not { } secret)
            return Problems.Invalid("Der Schlüssel ist ungültig. Beginne die Einrichtung noch einmal.");
        var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
        if (user is null)
            return Results.Unauthorized();
        if (!HasPassword(user, body.Password, hasher))
            return Problems.Invalid(WrongPassword);
        if (user.TotpSecret is not null)
            return Problems.Conflict(AlreadyOn);
        if (Totp.Match(secret, body.Code?.Replace(" ", "") ?? "", time.GetUtcNow()) is not { } step)
            return Problems.Invalid(WrongCode);

        return await twoFactor.EnableAsync(user.Id, secret, step) is { } codes
            ? Results.Ok(new RecoveryCodeList(codes))
            : Problems.Conflict(AlreadyOn);
    }

    private static async Task<IResult> NewRecoveryCodes(
        TwoFactorConfirmation body, ClaimsPrincipal principal, ArchieveDb db, IPasswordHasher<User> hasher,
        TwoFactor twoFactor)
    {
        var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
        if (user is null)
            return Results.Unauthorized();
        if (!HasPassword(user, body.Password, hasher))
            return Problems.Invalid(WrongPassword);

        // The code is used up and the codes are replaced together.
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await CheckCodeAsync(user, body.Code, db, twoFactor) is { } problem)
            return problem;
        var codes = await twoFactor.ReplaceRecoveryCodesAsync(user.Id);
        await transaction.CommitAsync();
        return Results.Ok(new RecoveryCodeList(codes));
    }

    private static async Task<IResult> Disable(
        TwoFactorConfirmation body, ClaimsPrincipal principal, ArchieveDb db, IPasswordHasher<User> hasher,
        TwoFactor twoFactor)
    {
        var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
        if (user is null)
            return Results.Unauthorized();
        if (!HasPassword(user, body.Password, hasher))
            return Problems.Invalid(WrongPassword);

        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await CheckCodeAsync(user, body.Code, db, twoFactor) is { } problem)
            return problem;
        await TwoFactor.RemoveAsync(db, user.Id);
        await transaction.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Reset(
        Guid id, ClaimsPrincipal principal, ArchieveDb db, TwoFactorGuard guard)
    {
        if (id == SessionAuth.UserId(principal))
            return Problems.Conflict("Deine eigene Zwei-Faktor-Anmeldung schaltest du in den Kontoeinstellungen aus.");
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (!await TwoFactor.RemoveAsync(db, id))
            return Problems.NotFound("Diesen Nutzer gibt es nicht mehr.");
        await transaction.CommitAsync();
        guard.Clear(id);
        return Results.NoContent();
    }

    internal static bool HasPassword(User user, string? password, IPasswordHasher<User> hasher) =>
        hasher.VerifyHashedPassword(user, user.PasswordHash, password ?? "") != PasswordVerificationResult.Failed;

    internal static async Task<IResult?> CheckCodeAsync(User user, string? code, ArchieveDb db, TwoFactor twoFactor)
    {
        // Read again inside the transaction, another request may have turned it off or on.
        await db.Entry(user).ReloadAsync();
        if (user.TotpSecret is null)
            return Problems.Conflict(NotOn);
        return await twoFactor.UseAsync(user, code) switch
        {
            CodeResult.Accepted => null,
            CodeResult.Locked => Problems.TooManyRequests(Locked),
            _ => Problems.Invalid(WrongCode),
        };
    }
}
