using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Fido2NetLib;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

public record PasskeyInfo(Guid Id, string Name, string Origin, DateTime CreatedAt, DateTime? LastUsedAt)
{
    public static PasskeyInfo From(Passkey p) => new(p.Id, p.Name, p.Origin, p.CreatedAt, p.LastUsedAt);
}

/// <param name="Code">Time-based or recovery code, for accounts with two-factor sign-in.</param>
public record PasskeyPermission(string? Password, string? Code = null);

/// <param name="Options">WebAuthn options in their JSON form, binary values as base64url.</param>
public record PasskeyOptions(string Token, JsonNode Options);

public record NewPasskey(string? Token, string? Name, JsonElement? Credential);
public record PasskeyCredentials(string? Token, JsonElement? Credential);

/// <summary>The own passkeys, and signing in with one.</summary>
public static class PasskeyEndpoints
{
    public const string NotPossible = "Passkeys gehen nur über HTTPS und mit einem Namen statt einer IP-Adresse.";
    public const string TooSlow = "Das hat zu lange gedauert. Versuche es noch einmal.";
    public const string Unverified = "Der Passkey konnte nicht geprüft werden. Versuche es noch einmal.";
    public const string Unknown = "Dieser Passkey passt zu keinem Konto. Melde dich mit deinem Passwort an.";

    private const string Known = "Diesen Passkey gibt es schon.";

    private static readonly string TooMany =
        $"Mehr als {Passkey.MaxPerUser} Passkeys gehen nicht. Lösche zuerst einen.";

    public static void Map(RouteGroupBuilder api)
    {
        var own = api.MapGroup("/account/passkeys").RequireAuthorization();
        own.MapGet("", List);
        own.MapPost("/options", CreationOptions).RequireRateLimiting(AccountEndpoints.RateLimit);
        own.MapPost("", Add);
        own.MapDelete("/{id:guid}", Delete);
        api.MapPost("/login/passkey/options", SignInOptions).RequireRateLimiting(AccountEndpoints.RateLimit);
        api.MapPost("/login/passkey", SignIn).RequireRateLimiting(AccountEndpoints.RateLimit);
    }

    private static async Task<List<PasskeyInfo>> List(ClaimsPrincipal principal, ArchieveDb db)
    {
        var id = SessionAuth.UserId(principal);
        var passkeys = await db.Passkeys.Where(p => p.UserId == id)
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).ToListAsync();
        return [.. passkeys.Select(PasskeyInfo.From)];
    }

    // Wrong input is 400 here, because the web UI signs out on 401.
    private static async Task<IResult> CreationOptions(
        PasskeyPermission body, HttpContext http, ClaimsPrincipal principal, ArchieveDb db,
        IPasswordHasher<User> hasher, TwoFactor twoFactor, PasskeyChallenges challenges)
    {
        if (Passkeys.For(http.Request) is not { } passkeys)
            return Problems.Invalid(NotPossible);
        var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
        if (user is null)
            return Results.Unauthorized();
        if (!TwoFactorEndpoints.HasPassword(user, body.Password, hasher))
            return Problems.Invalid(TwoFactorEndpoints.WrongPassword);

        var own = await db.Passkeys.Where(p => p.UserId == user.Id).ToListAsync();
        if (own.Count >= Passkey.MaxPerUser)
            return Problems.Conflict(TooMany);
        // A passkey gets around the code, so adding one needs it.
        if (user.TotpSecret is not null
            && await TwoFactorEndpoints.CheckCodeAsync(user, body.Code, db, twoFactor) is { } problem)
            return problem;

        // Also those of other ports: an authenticator keeps one per RP ID and account, a second one replaces it.
        var sameHost = own.Where(p => Passkeys.RpIdOf(p.Origin) == passkeys.RpId).Select(p => p.CredentialId);
        var options = passkeys.CreationOptions(user, sameHost);
        var token = challenges.Add(new PasskeyCreation(passkeys.Origin, user.Id, options));
        return Results.Ok(new PasskeyOptions(token, JsonNode.Parse(options.ToJson())!));
    }

    private static async Task<IResult> Add(
        NewPasskey body, HttpContext http, ClaimsPrincipal principal, ArchieveDb db, PasskeyChallenges challenges,
        TimeProvider time, ILogger<Passkeys> logger)
    {
        // Checked first, so that a bad name does not use up the token.
        var name = body.Name?.Trim() ?? "";
        if (name.Length is 0 or > Passkey.MaxName || name.Any(char.IsControl))
            return Problems.Invalid($"Der Name muss 1 bis {Passkey.MaxName} Zeichen lang sein.");
        if (Passkeys.For(http.Request) is not { } passkeys)
            return Problems.Invalid(NotPossible);

        var user = SessionAuth.UserId(principal);
        if (challenges.Take(body.Token) is not PasskeyCreation challenge
            || challenge.UserId != user || challenge.Origin != passkeys.Origin)
            return Problems.Invalid(TooSlow);
        if (Passkeys.Read<AuthenticatorAttestationRawResponse>(body.Credential) is not { } response
            || await passkeys.VerifyCreationAsync(response, challenge.Options, http.RequestAborted) is not { } credential)
            return Problems.Invalid(Unverified);

        // The write lock keeps parallel requests from getting past both checks.
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await db.Passkeys.AnyAsync(p => p.CredentialId == credential.Id))
            return Problems.Conflict(Known);
        if (await db.Passkeys.CountAsync(p => p.UserId == user) >= Passkey.MaxPerUser)
            return Problems.Conflict(TooMany);
        if (await db.Users.FindAsync(user) is not { } account)
            return Results.Unauthorized();
        var passkey = new Passkey
        {
            UserId = user,
            CredentialId = credential.Id,
            PublicKey = credential.PublicKey,
            SignCount = credential.SignCount,
            Origin = passkeys.Origin,
            Name = name,
            CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        db.Passkeys.Add(passkey);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        logger.LogInformation("Passkey added for \"{Name}\".", account.Name);
        return Results.Ok(PasskeyInfo.From(passkey));
    }

    private static async Task<IResult> Delete(Guid id, ClaimsPrincipal principal, ArchieveDb db)
    {
        var user = SessionAuth.UserId(principal);
        var deleted = await db.Passkeys.Where(p => p.Id == id && p.UserId == user).ExecuteDeleteAsync();
        return deleted == 0 ? Problems.NotFound("Diesen Passkey gibt es nicht mehr.") : Results.NoContent();
    }

    private static IResult SignInOptions(HttpContext http, PasskeyChallenges challenges)
    {
        if (Passkeys.For(http.Request) is not { } passkeys)
            return Problems.Invalid(NotPossible);
        var options = passkeys.SignInOptions();
        var token = challenges.Add(new PasskeySignIn(passkeys.Origin, options));
        return Results.Ok(new PasskeyOptions(token, JsonNode.Parse(options.ToJson())!));
    }

    // No code is asked for: the authenticator has checked PIN or fingerprint.
    private static async Task<IResult> SignIn(
        PasskeyCredentials body, HttpContext http, ArchieveDb db, PasskeyChallenges challenges, TimeProvider time,
        ILogger<Passkeys> logger)
    {
        if (Passkeys.For(http.Request) is not { } passkeys)
            return Problems.Invalid(NotPossible);
        if (challenges.Take(body.Token) is not PasskeySignIn challenge || challenge.Origin != passkeys.Origin)
            return Problems.Unauthorized(TooSlow);
        if (Passkeys.Read<AuthenticatorAssertionRawResponse>(body.Credential) is not { RawId: { } credentialId } response)
            return Problems.Unauthorized(Unknown);

        var passkey = await db.Passkeys.AsNoTracking().SingleOrDefaultAsync(p => p.CredentialId == credentialId);
        if (passkey is null || await db.Users.FindAsync(passkey.UserId) is not { } user)
            return Problems.Unauthorized(Unknown);
        // The origin has to be the stored one, see Passkeys.For.
        if (passkey.Origin != passkeys.Origin
            || await passkeys.VerifySignInAsync(response, challenge.Options, passkey, http.RequestAborted) is not { } count)
        {
            logger.LogWarning("A sign-in with a passkey of \"{Name}\" did not pass the check.", user.Name);
            return Problems.Unauthorized(Unknown);
        }

        var now = time.GetUtcNow().UtcDateTime;
        // Nothing if it was deleted or used meanwhile.
        var changed = await db.Passkeys.Where(p => p.Id == passkey.Id && p.SignCount == passkey.SignCount)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.SignCount, (long)count).SetProperty(p => p.LastUsedAt, now));
        if (changed != 1)
            return Problems.Unauthorized(Unknown);

        await SessionAuth.SignInAsync(http, db, user, now);
        return Results.Ok(UserInfo.From(user));
    }
}
