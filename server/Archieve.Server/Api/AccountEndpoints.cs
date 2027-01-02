using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>A sign-in with name and password.</summary>
/// <param name="Code">Time-based or recovery code, for accounts with two-factor sign-in.</param>
public record Credentials(string? Name, string? Password, string? Code = null);
public record RegisterRequest(string? Token, string? Name, string? Password);
public record PasswordChange(string? Current, string? New);
public record UserInfo(Guid Id, string Name, bool IsAdmin, DateTime CreatedAt, string DescriptionLanguage, bool TwoFactor)
{
    public static UserInfo From(User u) =>
        new(u.Id, u.Name, u.IsAdmin, u.CreatedAt, u.DescriptionLanguage, u.TotpSecret is not null);
}
/// <summary>The language the signed-in user wants to read descriptions in.</summary>
/// <param name="Language">"de" or "en".</param>
public record LanguageChange(string? Language);
public record Status(bool SetupRequired, UserInfo? User);

/// <summary>First-run setup, sign-in, registration by invite and the user's own account.</summary>
public static class AccountEndpoints
{
    public const string RateLimit = "credentials";

    public static readonly string[] Languages = ["de", "en"];

    // Verified against when the name is unknown, so that response times do not reveal which names exist.
    private static readonly string DummyHash = new PasswordHasher<User>().HashPassword(null!, Tokens.Create());

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/status", GetStatus);
        api.MapPost("/setup", Setup).RequireRateLimiting(RateLimit);
        api.MapPost("/login", Login).RequireRateLimiting(RateLimit);
        api.MapPost("/register", Register).RequireRateLimiting(RateLimit);
        api.MapPost("/logout", Logout).RequireAuthorization();
        api.MapPut("/account/password", ChangePassword).RequireAuthorization().RequireRateLimiting(RateLimit);
        api.MapPut("/account/description-language", ChangeLanguage).RequireAuthorization();
    }

    private static async Task<IResult> ChangeLanguage(LanguageChange body, ClaimsPrincipal principal, ArchieveDb db)
    {
        if (body.Language is null || !Languages.Contains(body.Language))
            return Problems.Invalid("Als Sprache der Beschreibungen gibt es Deutsch (de) und Englisch (en).");
        var id = SessionAuth.UserId(principal);
        await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DescriptionLanguage, body.Language));
        return Results.NoContent();
    }

    private static async Task<Status> GetStatus(ClaimsPrincipal principal, ArchieveDb db)
    {
        if (principal.Identity?.IsAuthenticated == true)
        {
            var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
            if (user is not null)
                return new Status(false, UserInfo.From(user));
        }
        return new Status(!await db.Users.AnyAsync(), null);
    }

    private static async Task<IResult> Setup(
        RegisterRequest body, HttpContext http, ArchieveDb db, SetupToken setupToken, IPasswordHasher<User> hasher,
        TimeProvider time)
    {
        if (Validation.Check(body.Name, body.Password) is { } problem)
            return problem;

        // The transaction takes SQLite's write lock, so two setups at once cannot both succeed.
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await db.Users.AnyAsync())
            return Problems.Conflict("Archieve ist bereits eingerichtet.");
        if (!setupToken.Matches(body.Token))
            return Problems.Forbidden("Das Token stimmt nicht. Es steht im Log des Servers. Nach einem Neustart gilt nur das neueste.");

        var user = NewUser(body.Name!, body.Password!, isAdmin: true, hasher, time);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await SessionAuth.SignInAsync(http, db, user, time.GetUtcNow().UtcDateTime);
        await transaction.CommitAsync();
        setupToken.Forget();
        return Results.Ok(UserInfo.From(user));
    }

    private static async Task<IResult> Login(
        Credentials body, HttpContext http, ArchieveDb db, IPasswordHasher<User> hasher, TwoFactor twoFactor,
        TimeProvider time)
    {
        var key = User.KeyFor(body.Name ?? "");
        var user = await db.Users.SingleOrDefaultAsync(u => u.NameKey == key);
        var result = hasher.VerifyHashedPassword(user!, user?.PasswordHash ?? DummyHash, body.Password ?? "");
        if (user is null || result == PasswordVerificationResult.Failed)
            return Problems.Unauthorized("Name oder Passwort ist falsch.");

        if (user.TotpSecret is not null)
        {
            // Only old clients show this one, the others ask for the code.
            if (string.IsNullOrWhiteSpace(body.Code))
                return Problems.SecondFactor(StatusCodes.Status401Unauthorized,
                    "Dieses Konto braucht zusätzlich einen Code. Aktualisiere den Client, damit du ihn eingeben kannst.");
            switch (await twoFactor.UseAsync(user, body.Code))
            {
                case CodeResult.Wrong:
                    return Problems.SecondFactor(StatusCodes.Status401Unauthorized, TwoFactorEndpoints.WrongCode);
                case CodeResult.Locked:
                    return Problems.SecondFactor(StatusCodes.Status429TooManyRequests, TwoFactorEndpoints.Locked);
            }
        }

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = hasher.HashPassword(user, body.Password!);

        await SessionAuth.SignInAsync(http, db, user, time.GetUtcNow().UtcDateTime);
        return Results.Ok(UserInfo.From(user));
    }

    private static async Task<IResult> Register(
        RegisterRequest body, HttpContext http, ArchieveDb db, IPasswordHasher<User> hasher, TimeProvider time)
    {
        if (Validation.Check(body.Name, body.Password) is { } problem)
            return problem;

        var hash = Tokens.Hash(body.Token ?? "");
        var now = time.GetUtcNow().UtcDateTime;

        // One transaction: an invite is used up only if the account is really created.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var used = await db.Invites.Where(i => i.TokenHash == hash && i.ExpiresAt > now).ExecuteDeleteAsync();
        if (used == 0)
            return Problems.NotFound("Diese Einladung ist abgelaufen oder wurde schon benutzt.");

        var key = User.KeyFor(body.Name!);
        if (await db.Users.AnyAsync(u => u.NameKey == key))
            return Problems.Conflict("Dieser Name ist schon vergeben.");

        var user = NewUser(body.Name!, body.Password!, isAdmin: false, hasher, time);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await SessionAuth.SignInAsync(http, db, user, now);
        await transaction.CommitAsync();
        return Results.Ok(UserInfo.From(user));
    }

    private static async Task<IResult> Logout(ClaimsPrincipal principal, HttpContext http, ArchieveDb db)
    {
        var id = SessionAuth.SessionId(principal);
        await db.Sessions.Where(s => s.Id == id).ExecuteDeleteAsync();
        http.Response.Cookies.Delete(SessionAuth.CookieName);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangePassword(
        PasswordChange body, ClaimsPrincipal principal, ArchieveDb db, IPasswordHasher<User> hasher)
    {
        if (Validation.CheckPassword(body.New) is { } problem)
            return problem;

        var user = await db.Users.FindAsync(SessionAuth.UserId(principal));
        if (user is null)
            return Results.Unauthorized();
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, body.Current ?? "") == PasswordVerificationResult.Failed)
            return Problems.Invalid("Das aktuelle Passwort ist falsch.");

        user.PasswordHash = hasher.HashPassword(user, body.New!);
        await db.SaveChangesAsync();

        // Whoever knew the old password is signed out everywhere else.
        var current = SessionAuth.SessionId(principal);
        await db.Sessions.Where(s => s.UserId == user.Id && s.Id != current).ExecuteDeleteAsync();
        return Results.NoContent();
    }

    private static User NewUser(
        string name, string password, bool isAdmin, IPasswordHasher<User> hasher, TimeProvider time) => new()
    {
        Name = name.Trim(),
        NameKey = User.KeyFor(name),
        PasswordHash = hasher.HashPassword(null!, password),
        IsAdmin = isAdmin,
        CreatedAt = time.GetUtcNow().UtcDateTime,
    };
}
