using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Xunit;

namespace Archieve.Server.Tests;

public class AccountTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Status?> StatusAsync(HttpClient client) => client.GetFromJsonAsync<Status>("/api/status", Ct);

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string name, string password) =>
        client.PostAsJsonAsync("/api/login", new Credentials(name, password), Ct);

    [Fact]
    public async Task Setup_creates_a_signed_in_admin_and_works_only_once()
    {
        await using var server = new TestServer();
        Assert.True((await StatusAsync(server.CreateClient()))!.SetupRequired);

        var admin = await server.CreateAdminAsync();
        var status = await StatusAsync(admin);
        Assert.False(status!.SetupRequired);
        Assert.True(status.User!.IsAdmin);

        var second = await server.CreateClient()
            .PostAsJsonAsync("/api/setup", new Credentials("Eve", TestServer.Password), Ct);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Simultaneous_setups_create_only_one_admin()
    {
        await using var server = new TestServer();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => server.CreateClient()
            .PostAsJsonAsync("/api/setup", new Credentials($"Nutzer{i}", TestServer.Password), Ct)));
        Assert.Single(results, r => r.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("", TestServer.Password)]
    [InlineData("   ", TestServer.Password)]
    [InlineData("Jens", "zu kurz")]
    [InlineData(null, null)]
    public async Task Setup_rejects_bad_input(string? name, string? password)
    {
        await using var server = new TestServer();
        var response = await server.CreateClient().PostAsJsonAsync("/api/setup", new Credentials(name, password), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Login_ignores_the_case_of_the_name_but_checks_the_password()
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        var client = server.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "Jens", "falsches Passwort")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "Niemand", TestServer.Password)).StatusCode);
        Assert.Null((await StatusAsync(client))!.User);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, " jENS ", TestServer.Password)).StatusCode);
        Assert.Equal("Jens", (await StatusAsync(client))!.User!.Name);
    }

    [Fact]
    public async Task Session_token_also_works_as_bearer_and_dies_with_logout()
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        var browser = server.CreateClient();
        var login = await LoginAsync(browser, "Jens", TestServer.Password);
        var cookie = login.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        var token = cookie.Split(';')[0][(SessionAuth.CookieName.Length + 1)..];

        var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.NotNull((await StatusAsync(client))!.User);

        await browser.PostAsync("/api/logout", null, Ct);
        Assert.Null((await StatusAsync(client))!.User);
    }

    [Fact]
    public async Task Session_is_extended_by_use_and_expires_without_it()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();

        for (var i = 0; i < 3; i++)
        {
            server.Clock.Advance(TimeSpan.FromDays(20));
            Assert.NotNull((await StatusAsync(admin))!.User);
        }

        server.Clock.Advance(SessionAuth.Lifetime + TimeSpan.FromMinutes(1));
        Assert.Null((await StatusAsync(admin))!.User);
    }

    [Fact]
    public async Task Changing_the_password_signs_out_other_devices()
    {
        await using var server = new TestServer();
        var here = await server.CreateAdminAsync();
        var elsewhere = server.CreateClient();
        await LoginAsync(elsewhere, "Jens", TestServer.Password);

        var wrong = await here.PutAsJsonAsync("/api/account/password", new PasswordChange("falsch", "ganz neues Passwort"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.NotNull((await StatusAsync(elsewhere))!.User);

        var right = await here.PutAsJsonAsync(
            "/api/account/password", new PasswordChange(TestServer.Password, "ganz neues Passwort"), Ct);
        Assert.Equal(HttpStatusCode.NoContent, right.StatusCode);
        Assert.NotNull((await StatusAsync(here))!.User);
        Assert.Null((await StatusAsync(elsewhere))!.User);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(elsewhere, "Jens", TestServer.Password)).StatusCode);
    }

    [Fact]
    public async Task Too_many_login_attempts_are_blocked()
    {
        await using var server = new TestServer(attemptsPerMinute: 3);
        var client = server.CreateClient();
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "Jens", "geraten")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(client, "Jens", "geraten")).StatusCode);
    }
}
