using System.Security.Claims;
using System.Text.Encodings.Web;
using Archieve.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Archieve.Server.Auth;

/// <summary>
/// Accepts a session token from the browser's cookie or, for the desktop client, from an
/// "Authorization: Bearer" header.
/// </summary>
public class SessionAuth(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ArchieveDb db,
    TimeProvider time) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Session";
    public const string AdminPolicy = "Admin";
    public const string CookieName = "archieve_session";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private const string SessionIdClaim = "session";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken(Request);
        if (token is null)
            return AuthenticateResult.NoResult();

        var hash = Tokens.Hash(token);
        var now = time.GetUtcNow().UtcDateTime;
        var session = await db.Sessions.Include(s => s.User)
            .SingleOrDefaultAsync(s => s.TokenHash == hash && s.ExpiresAt > now, Context.RequestAborted);
        if (session is null)
            return AuthenticateResult.Fail("Unknown or expired session.");

        // Keep active users signed in, but write at most once a day.
        if (session.ExpiresAt - now < Lifetime - TimeSpan.FromDays(1))
        {
            session.ExpiresAt = now + Lifetime;
            await db.SaveChangesAsync(Context.RequestAborted);
            if (Request.Cookies.ContainsKey(CookieName))
                WriteCookie(Context, token, session.ExpiresAt);
        }

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, session.UserId.ToString()),
            new(SessionIdClaim, session.Id.ToString()),
        ];
        if (session.User.IsAdmin)
            claims.Add(new(ClaimTypes.Role, AdminPolicy));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    public static async Task SignInAsync(HttpContext http, ArchieveDb db, User user, DateTime now)
    {
        await db.Sessions.Where(s => s.ExpiresAt <= now).ExecuteDeleteAsync();

        var token = Tokens.Create();
        db.Sessions.Add(new Session
        {
            TokenHash = Tokens.Hash(token),
            UserId = user.Id,
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
        });
        await db.SaveChangesAsync();
        WriteCookie(http, token, now + Lifetime);
    }

    public static Guid UserId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static Guid SessionId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(SessionIdClaim)!);

    /// <summary>The token of an "Authorization: Bearer" header, or null if there is none.</summary>
    public static string? BearerToken(HttpRequest request)
    {
        const string bearer = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ? header[bearer.Length..].Trim() : null;
    }

    private static string? ReadToken(HttpRequest request) => BearerToken(request) ?? request.Cookies[CookieName];

    // SameSite=Strict keeps other sites from sending requests in the user's name. It does not look at
    // the port though, so OwnRequests checks every write as well.
    private static void WriteCookie(HttpContext http, string token, DateTime expires) =>
        http.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
            Expires = expires,
            Path = "/",
        });
}
