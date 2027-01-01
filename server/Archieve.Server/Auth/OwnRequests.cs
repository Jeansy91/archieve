using Archieve.Server.Api;

namespace Archieve.Server.Auth;

/// <summary>
/// Keeps other pages from writing in the user's name. The cookie's SameSite=Strict does not look at the
/// port, so another page on the same host would get the cookie too.
/// </summary>
public static class OwnRequests
{
    /// <summary>
    /// The web UI marks its requests with it. Another origin can only add it after a CORS preflight,
    /// which the server never allows.
    /// </summary>
    public const string Header = "X-Archieve";

    public static Task CheckAsync(HttpContext http, RequestDelegate next) =>
        IsAllowed(http.Request)
            ? next(http)
            : Problems.Forbidden(
                    "Diese Anfrage kam nicht von der Oberfläche von Archieve. Lade die Seite neu und versuche es noch einmal.")
                .ExecuteAsync(http);

    private static bool IsAllowed(HttpRequest request)
    {
        var method = request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method))
            return true;

        // The desktop client. The cookie is never read then.
        if (SessionAuth.BearerToken(request) is not null)
            return true;

        // Only sent over HTTPS and on localhost, but where it is there, the browser vouches for it.
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site is not ("" or "same-origin" or "none"))
            return false;

        // Origin is not compared with Host, because reverse proxies may rewrite Host.
        if (request.Headers.ContainsKey(Header))
            return true;

        // Without any sign of a browser or a session there is nobody to act for, as when the
        // desktop client signs in.
        return !request.Headers.ContainsKey("Origin") && site.Length == 0
            && !request.Cookies.ContainsKey(SessionAuth.CookieName);
    }
}
