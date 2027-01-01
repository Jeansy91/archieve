using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

public class OwnRequestTests
{
    private const string Refusal =
        "Diese Anfrage kam nicht von der Oberfläche von Archieve. Lade die Seite neu und versuche es noch einmal.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    // Another site.
    [InlineData("https://evil.example", "cross-site", false)]
    // The same host with another port, over localhost or HTTPS and over plain HTTP.
    [InlineData("http://localhost:9000", "same-site", false)]
    [InlineData("http://localhost:9000", null, false)]
    [InlineData("null", null, false)]
    // The cookie alone.
    [InlineData(null, null, false)]
    // The browser's word counts more than the header.
    [InlineData("https://evil.example", "cross-site", true)]
    [InlineData("http://localhost:9000", "same-site", true)]
    public async Task Writes_of_other_pages_are_rejected(string? origin, string? site, bool marked)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (other, cookie) = await StrangerAsync(server);

        foreach (var url in new[] { "/api/invites", "/api/logout" })
        {
            var response = await other.SendAsync(Request("POST", url, cookie, origin, site, marked), Ct);
            await AssertRefusedAsync(response);
        }

        Assert.Empty((await admin.GetFromJsonAsync<InviteInfo[]>("/api/invites", Ct))!);
        Assert.NotNull((await admin.GetFromJsonAsync<Status>("/api/status", Ct))!.User);
    }

    [Theory]
    [InlineData(null, "http://localhost", "same-origin")]
    [InlineData(null, "http://localhost", null)]
    [InlineData(null, null, "none")]
    // Behind a reverse proxy that rewrites Host.
    [InlineData("archieve:8080", "https://spiele.example.org", "same-origin")]
    [InlineData("archieve:8080", "https://spiele.example.org", null)]
    [InlineData("archieve:8080", "https://spiele.example.org:8443", null)]
    public async Task Writes_of_the_own_ui_pass(string? host, string? origin, string? site)
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        var (browser, cookie) = await StrangerAsync(server);

        var request = Request("POST", "/api/invites", cookie, origin, site, marked: true);
        request.Headers.Host = host;
        var response = await browser.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_desktop_client_signs_in_and_writes_without_the_header()
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        // No header, no cookie, no Origin: the session cookie of the admin is not involved.
        var (client, cookie) = await StrangerAsync(server);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", cookie[(SessionAuth.CookieName.Length + 1)..]);
        var response = await client.PostAsync("/api/invites", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Foreign_login_attempts_do_not_use_up_the_limit()
    {
        await using var server = new TestServer(attemptsPerMinute: 1);
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Remove(OwnRequests.Header);
        var credentials = new Credentials("Jens", "geraten");

        for (var i = 0; i < 3; i++)
        {
            var request = Request("POST", "/api/login", null, "https://evil.example", "cross-site", marked: false);
            request.Content = JsonContent.Create(credentials);
            await AssertRefusedAsync(await client.SendAsync(request, Ct));
        }

        client.DefaultRequestHeaders.Add(OwnRequests.Header, "1");
        var first = await client.PostAsJsonAsync("/api/login", credentials, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        var second = await client.PostAsJsonAsync("/api/login", credentials, Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public async Task Every_writing_endpoint_is_checked()
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        var (other, cookie) = await StrangerAsync(server);

        var writes = server.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Where(m => m is "POST" or "PUT" or "DELETE" or "PATCH")
                .Select(m => (Method: m, Route: e.RoutePattern.RawText!)))
            .ToList();

        Assert.NotEmpty(writes);
        foreach (var (method, route) in writes)
        {
            var url = Regex.Replace(route, @"\{[^}]+\}",
                p => p.Value.Contains("system") ? "windows" : Guid.NewGuid().ToString());
            var response = await other.SendAsync(
                Request(method, url, cookie, "https://evil.example", "cross-site", marked: false), Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {route}: {response.StatusCode}");
        }
    }

    [Fact]
    public async Task Reading_is_not_checked()
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        var (other, cookie) = await StrangerAsync(server);

        var response = await other.SendAsync(
            Request("GET", "/api/status", cookie, "https://evil.example", "cross-site", marked: false), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// A client that sends nothing by itself, and the cookie of a new session of the admin. It signs in
    /// like the desktop client does.
    /// </summary>
    private static async Task<(HttpClient Client, string Cookie)> StrangerAsync(TestServer server)
    {
        var client = server.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Remove(OwnRequests.Header);
        var login = await client.PostAsJsonAsync("/api/login", new Credentials("Jens", TestServer.Password), Ct);
        login.EnsureSuccessStatusCode();
        return (client, login.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }

    private static HttpRequestMessage Request(
        string method, string url, string? cookie, string? origin, string? site, bool marked)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        if (site is not null)
            request.Headers.Add("Sec-Fetch-Site", site);
        if (marked)
            request.Headers.Add(OwnRequests.Header, "1");
        return request;
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(Refusal, (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Detail);
    }
}
