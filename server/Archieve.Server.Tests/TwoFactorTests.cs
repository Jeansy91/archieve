using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Archieve.Server.Tests;

public class TwoFactorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Warnings : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Texts { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Texts.Enqueue(formatter(state, exception));
        }

        public void Dispose() { }
    }

    private record Account(HttpClient Client, UserInfo User, string Secret, string[] RecoveryCodes);

    private static string Code(TestServer server, string secret, int stepsAway = 0) =>
        Totp.Code(Totp.DecodeSecret(secret)!, Totp.Step(server.Clock.GetUtcNow()) + stepsAway);

    /// <summary>A code that none of the three accepted time steps has.</summary>
    private static string WrongCode(TestServer server, string secret) =>
        Enumerable.Range(0, 4).Select(i => $"{i:D6}")
            .First(c => Enumerable.Range(-1, 3).All(step => Code(server, secret, step) != c));

    private static void NextStep(TestServer server) => server.Clock.Advance(TimeSpan.FromSeconds(30));

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string? code, string name = "Jens") =>
        client.PostAsJsonAsync("/api/login", new Credentials(name, TestServer.Password, code), Ct);

    private static async Task<TwoFactorState> StateAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<TwoFactorState>("/api/account/two-factor", Ct))!;

    private static async Task<TwoFactorSecret> SecretAsync(HttpClient client)
    {
        var response = await client.PostAsync("/api/account/two-factor/secret", null, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TwoFactorSecret>(Ct))!;
    }

    private static Task<HttpResponseMessage> EnableAsync(
        HttpClient client, string? secret, string? code, string password = TestServer.Password) =>
        client.PutAsJsonAsync("/api/account/two-factor", new TwoFactorSetup(password, secret, code), Ct);

    private static Task<HttpResponseMessage> RegenerateAsync(
        HttpClient client, string? code, string password = TestServer.Password) =>
        client.PostAsJsonAsync("/api/account/two-factor/recovery-codes", new TwoFactorConfirmation(password, code), Ct);

    private static Task<HttpResponseMessage> DisableAsync(
        HttpClient client, string? code, string password = TestServer.Password) =>
        client.PostAsJsonAsync("/api/account/two-factor/disable", new TwoFactorConfirmation(password, code), Ct);

    private static async Task<string[]> CodesAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RecoveryCodeList>(Ct))!.RecoveryCodes;
    }

    private static async Task<Account> TurnOnAsync(TestServer server, HttpClient client)
    {
        var secret = (await SecretAsync(client)).Secret;
        var codes = await CodesAsync(await EnableAsync(client, secret, Code(server, secret)));
        var user = (await client.GetFromJsonAsync<Status>("/api/status", Ct))!.User!;
        // The code that turned it on is used up.
        NextStep(server);
        return new Account(client, user, secret, codes);
    }

    private static async Task<Account> AdminAsync(TestServer server) =>
        await TurnOnAsync(server, await server.CreateAdminAsync());

    /// <summary>The detail of an error that asks for the second factor.</summary>
    private static async Task<string> AsksForCodeAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("secondFactor").GetBoolean());
        return problem.GetProperty("detail").GetString()!;
    }

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1111111111, "050471")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    [InlineData(20000000000, "353130")]
    public void Codes_match_the_rfc_6238_vectors(long seconds, string code)
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        var time = DateTimeOffset.FromUnixTimeSeconds(seconds);
        Assert.Equal(code, Totp.Code(secret, Totp.Step(time)));
        Assert.Equal(Totp.Step(time), Totp.Match(secret, code, time));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Encode(secret));
        Assert.Equal(secret, Totp.DecodeSecret("gezdgnbvgy3tqojqgezdgnbvgy3tqojq"));
    }

    [Fact]
    public async Task Turning_it_on_signing_in_and_turning_it_off()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        Assert.Equal(new TwoFactorState(false, 0), await StateAsync(admin));
        // Without it, a code is ignored.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), "123456")).StatusCode);

        var offer = await SecretAsync(admin);
        Assert.Equal(20, Totp.DecodeSecret(offer.Secret)!.Length);
        Assert.Equal($"otpauth://totp/Archieve:Jens?secret={offer.Secret}&issuer=Archieve", offer.Uri);
        Assert.NotEqual(offer.Secret, (await SecretAsync(admin)).Secret);
        Assert.False((await StateAsync(admin)).Enabled);

        var other = server.CreateClient();
        await LoginAsync(other, null);

        var account = await TurnOnAsync(server, admin);
        Assert.True(account.User.TwoFactor);
        Assert.Equal(10, account.RecoveryCodes.Distinct().Count());
        Assert.All(account.RecoveryCodes, c => Assert.Matches("^[a-z2-7]{4}-[a-z2-7]{4}-[a-z2-7]{4}$", c));
        Assert.Equal(new TwoFactorState(true, 10), await StateAsync(admin));
        // Other sessions stay.
        Assert.NotNull((await other.GetFromJsonAsync<Status>("/api/status", Ct))!.User);

        var client = server.CreateClient();
        var signedIn = await LoginAsync(client, Code(server, account.Secret));
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.True((await signedIn.Content.ReadFromJsonAsync<UserInfo>(Ct))!.TwoFactor);

        NextStep(server);
        Assert.Equal(HttpStatusCode.NoContent, (await DisableAsync(admin, Code(server, account.Secret))).StatusCode);
        Assert.Equal(new TwoFactorState(false, 0), await StateAsync(admin));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DisableAsync(admin, "123456")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await RegenerateAsync(admin, "123456")).StatusCode);
    }

    [Fact]
    public async Task Missing_wrong_and_used_codes_do_not_sign_in()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);
        var client = server.CreateClient();

        foreach (var missing in new[] { null, "  " })
            Assert.Contains("zusätzlich einen Code",
                await AsksForCodeAsync(await LoginAsync(client, missing), HttpStatusCode.Unauthorized));
        Assert.Equal(TwoFactorEndpoints.WrongCode, await AsksForCodeAsync(
            await LoginAsync(client, WrongCode(server, account.Secret)), HttpStatusCode.Unauthorized));

        // The password is checked first.
        var wrongPassword = await client.PostAsJsonAsync(
            "/api/login", new Credentials("Jens", "falsches Passwort", Code(server, account.Secret)), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.DoesNotContain("secondFactor", await wrongPassword.Content.ReadAsStringAsync(Ct));

        var code = Code(server, account.Secret);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, code)).StatusCode);
        await AsksForCodeAsync(await LoginAsync(server.CreateClient(), code), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Codes_are_accepted_one_step_before_and_after()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);
        server.Clock.Advance(TimeSpan.FromMinutes(5));

        foreach (var away in new[] { -2, 2 })
            await AsksForCodeAsync(
                await LoginAsync(server.CreateClient(), Code(server, account.Secret, away)), HttpStatusCode.Unauthorized);
        foreach (var away in new[] { -1, 0, 1 })
            Assert.Equal(HttpStatusCode.OK,
                (await LoginAsync(server.CreateClient(), Code(server, account.Secret, away))).StatusCode);
        // Older than the last one that was accepted.
        await AsksForCodeAsync(
            await LoginAsync(server.CreateClient(), Code(server, account.Secret)), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_recovery_code_works_once()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);

        var typed = " " + account.RecoveryCodes[0].ToUpperInvariant().Replace("-", " ") + " ";
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), typed)).StatusCode);
        await AsksForCodeAsync(
            await LoginAsync(server.CreateClient(), account.RecoveryCodes[0]), HttpStatusCode.Unauthorized);

        var parallel = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => LoginAsync(server.CreateClient(), account.RecoveryCodes[1])));
        Assert.Single(parallel, r => r.IsSuccessStatusCode);
        Assert.Equal(8, (await StateAsync(account.Client)).RecoveryCodesLeft);
    }

    [Fact]
    public async Task A_time_based_code_works_once_even_in_parallel()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);
        var code = Code(server, account.Secret);

        var parallel = await Task.WhenAll(Enumerable.Range(0, TwoFactorGuard.MaxAttempts)
            .Select(_ => LoginAsync(server.CreateClient(), code)));
        Assert.Single(parallel, r => r.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Only_one_of_two_parallel_setups_wins()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var secrets = new[] { (await SecretAsync(admin)).Secret, (await SecretAsync(admin)).Secret };

        var results = await Task.WhenAll(secrets.Select(s => EnableAsync(admin, s, Code(server, s))));
        var winner = Array.FindIndex(results, r => r.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, results[1 - winner].StatusCode);
        var codes = await CodesAsync(results[winner]);
        Assert.Equal(10, (await StateAsync(admin)).RecoveryCodesLeft);

        NextStep(server);
        Assert.Equal(HttpStatusCode.OK,
            (await LoginAsync(server.CreateClient(), Code(server, secrets[winner]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), codes[0])).StatusCode);
    }

    [Fact]
    public async Task New_recovery_codes_replace_the_old_ones()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);

        var fresh = await CodesAsync(await RegenerateAsync(account.Client, account.RecoveryCodes[0]));
        Assert.Equal(10, fresh.Length);
        Assert.Empty(fresh.Intersect(account.RecoveryCodes));
        await AsksForCodeAsync(
            await LoginAsync(server.CreateClient(), account.RecoveryCodes[1]), HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), fresh[0])).StatusCode);

        var again = await CodesAsync(await RegenerateAsync(account.Client, Code(server, account.Secret)));
        Assert.Equal(10, again.Length);
        Assert.Equal(10, (await StateAsync(account.Client)).RecoveryCodesLeft);
    }

    [Fact]
    public async Task Five_wrong_codes_lock_time_based_codes_for_a_while()
    {
        using var warnings = new Warnings();
        await using var server = new TestServer(logs: warnings);
        var account = await AdminAsync(server);
        var client = server.CreateClient();

        for (var i = 0; i < TwoFactorGuard.MaxAttempts; i++)
            await AsksForCodeAsync(
                await LoginAsync(client, WrongCode(server, account.Secret)), HttpStatusCode.Unauthorized);
        Assert.Single(warnings.Texts, t => t.StartsWith("Too many wrong codes for \"Jens\"", StringComparison.Ordinal));
        Assert.Equal(TwoFactorEndpoints.Locked, await AsksForCodeAsync(
            await LoginAsync(client, Code(server, account.Secret)), HttpStatusCode.TooManyRequests));
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await DisableAsync(account.Client, Code(server, account.Secret))).StatusCode);

        // Recovery codes are not blocked.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, account.RecoveryCodes[0])).StatusCode);

        server.Clock.Advance(TwoFactorGuard.LockTime - TimeSpan.FromSeconds(1));
        await AsksForCodeAsync(await LoginAsync(client, Code(server, account.Secret)), HttpStatusCode.TooManyRequests);
        server.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, Code(server, account.Secret))).StatusCode);
    }

    [Fact]
    public async Task A_right_code_clears_the_wrong_ones()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);

        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < TwoFactorGuard.MaxAttempts - 1; i++)
                await LoginAsync(server.CreateClient(), WrongCode(server, account.Secret));
            Assert.Equal(HttpStatusCode.OK,
                (await LoginAsync(server.CreateClient(), Code(server, account.Secret))).StatusCode);
            NextStep(server);
        }
    }

    [Fact]
    public async Task Changes_need_the_password_and_a_code()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var secret = (await SecretAsync(admin)).Secret;

        Assert.Equal(HttpStatusCode.BadRequest,
            (await EnableAsync(admin, secret, Code(server, secret), "falsch")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await EnableAsync(admin, secret, WrongCode(server, secret))).StatusCode);
        foreach (var bad in new[] { null, "ABCD", new string('1', 32) })
            Assert.Equal(HttpStatusCode.BadRequest, (await EnableAsync(admin, bad, "123456")).StatusCode);
        Assert.False((await StateAsync(admin)).Enabled);

        var account = await TurnOnAsync(server, admin);
        var code = Code(server, account.Secret);
        Assert.Equal(HttpStatusCode.Conflict, (await EnableAsync(admin, secret, Code(server, secret))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RegenerateAsync(admin, code, "falsch")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DisableAsync(admin, code, "falsch")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RegenerateAsync(admin, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DisableAsync(admin, WrongCode(server, account.Secret))).StatusCode);
        Assert.Equal(new TwoFactorState(true, 10), await StateAsync(admin));
    }

    [Theory]
    [InlineData("GET", "/api/account/two-factor")]
    [InlineData("POST", "/api/account/two-factor/secret")]
    [InlineData("PUT", "/api/account/two-factor")]
    [InlineData("POST", "/api/account/two-factor/recovery-codes")]
    [InlineData("POST", "/api/account/two-factor/disable")]
    [InlineData("DELETE", "/api/users/00000000-0000-0000-0000-000000000001/two-factor")]
    public async Task Strangers_are_refused(string method, string url)
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = JsonContent.Create(new { }) };
        var response = await server.CreateClient().SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task An_admin_turns_it_off_for_others_only()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var me = (await admin.GetFromJsonAsync<Status>("/api/status", Ct))!.User!;
        var (member, mia) = await server.CreateMemberAsync(admin, "Mia");
        await TurnOnAsync(server, member);
        var users = (await admin.GetFromJsonAsync<List<UserInfo>>("/api/users", Ct))!;
        Assert.True(users.Single(u => u.Id == mia.Id).TwoFactor);

        Assert.Equal(HttpStatusCode.Forbidden, (await member.DeleteAsync($"/api/users/{me.Id}/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/users/{me.Id}/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.DeleteAsync($"/api/users/{Guid.NewGuid()}/two-factor", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{mia.Id}/two-factor", Ct)).StatusCode);
        Assert.Equal(new TwoFactorState(false, 0), await StateAsync(member));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), null, "Mia")).StatusCode);
    }

    [Fact]
    public async Task The_command_turns_it_off_while_the_server_runs()
    {
        await using var server = new TestServer();
        var account = await AdminAsync(server);

        using var unknown = new StringWriter();
        Assert.Equal(1, await TwoFactorReset.RunAsync("Niemand", server.Data, unknown));
        Assert.Contains("no account", unknown.ToString());
        Assert.True((await StateAsync(account.Client)).Enabled);

        Assert.Equal(0, await TwoFactorReset.RunAsync(" jENS ", server.Data, TextWriter.Null));
        Assert.Equal(new TwoFactorState(false, 0), await StateAsync(account.Client));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server.CreateClient(), null)).StatusCode);
    }

    [Fact]
    public async Task The_command_never_creates_a_database()
    {
        var folder = Directory.CreateTempSubdirectory("archieve-test-").FullName;
        try
        {
            using var output = new StringWriter();
            Assert.Equal(1, await TwoFactorReset.RunAsync("Jens", folder, output));
            Assert.Contains("no database", output.ToString());
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_a_user_removes_the_recovery_codes()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, mia) = await server.CreateMemberAsync(admin, "Mia");
        await TurnOnAsync(server, member);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{mia.Id}", Ct)).StatusCode);
        using var scope = server.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<ArchieveDb>().RecoveryCodes);
    }
}
