using System.Collections.Concurrent;
using System.Formats.Cbor;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Archieve.Server.Tests;

public class PasskeyTests
{
    private const string Origin = "https://archieve.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What the passkeys write to the log.</summary>
    private sealed class Logs : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(Passkeys).FullName ? new Logger(Entries) : NullLogger.Instance;

        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private sealed record Ceremony(string Token, JsonElement Options);

    private static HttpClient At(HttpClient client, string? origin = Origin)
    {
        client.DefaultRequestHeaders.Remove("Origin");
        if (origin is not null)
            client.DefaultRequestHeaders.Add("Origin", origin);
        return client;
    }

    private static async Task<HttpClient> AdminAsync(TestServer server) => At(await server.CreateAdminAsync());

    private static Task<HttpResponseMessage> AskToAddAsync(
        HttpClient client, string? password = TestServer.Password, string? code = null) =>
        client.PostAsJsonAsync("/api/account/passkeys/options", new PasskeyPermission(password, code), Ct);

    private static Task<HttpResponseMessage> AskToSignInAsync(HttpClient client) =>
        client.PostAsync("/api/login/passkey/options", null, Ct);

    private static async Task<Ceremony> CeremonyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return new Ceremony(body.GetProperty("token").GetString()!, body.GetProperty("options"));
    }

    private static Task<HttpResponseMessage> AddAsync(
        HttpClient client, string token, JsonNode? credential, string? name = "Laptop") =>
        client.PostAsJsonAsync("/api/account/passkeys", new { token, name, credential }, Ct);

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string token, JsonNode? credential) =>
        client.PostAsJsonAsync("/api/login/passkey", new { token, credential }, Ct);

    private static async Task<PasskeyInfo> RegisterAsync(
        HttpClient client, SoftAuthenticator key, string name = "Laptop", string? code = null)
    {
        var ceremony = await CeremonyAsync(await AskToAddAsync(client, code: code));
        var response = await AddAsync(client, ceremony.Token, key.Create(ceremony.Options), name);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PasskeyInfo>(Ct))!;
    }

    /// <summary>A sign-in with a fresh browser.</summary>
    private static async Task<HttpResponseMessage> UseAsync(
        TestServer server, SoftAuthenticator key, Tamper? tamper = null)
    {
        var client = At(server.CreateClient(), key.Origin);
        var ceremony = await CeremonyAsync(await AskToSignInAsync(client));
        return await SignInAsync(client, ceremony.Token, key.Get(ceremony.Options, tamper));
    }

    private static async Task<List<PasskeyInfo>> ListAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<List<PasskeyInfo>>("/api/account/passkeys", Ct))!;

    private static async Task RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(detail, problem.GetProperty("detail").GetString());
    }

    /// <returns>The secret and the recovery codes.</returns>
    private static async Task<(string Secret, string[] RecoveryCodes)> TurnOnTwoFactorAsync(
        TestServer server, HttpClient client)
    {
        var offer = await client.PostAsync("/api/account/two-factor/secret", null, Ct);
        var secret = (await offer.Content.ReadFromJsonAsync<TwoFactorSecret>(Ct))!.Secret;
        var enabled = await client.PutAsJsonAsync(
            "/api/account/two-factor", new TwoFactorSetup(TestServer.Password, secret, Code(server, secret)), Ct);
        var codes = (await enabled.Content.ReadFromJsonAsync<RecoveryCodeList>(Ct))!.RecoveryCodes;
        // The code that turned it on is used up.
        server.Clock.Advance(TimeSpan.FromSeconds(30));
        return (secret, codes);
    }

    private static string Code(TestServer server, string secret) =>
        Totp.Code(Totp.DecodeSecret(secret)!, Totp.Step(server.Clock.GetUtcNow()));

    /// <summary>A code that none of the three accepted time steps has.</summary>
    private static string WrongCode(TestServer server, string secret) =>
        Enumerable.Range(0, 4).Select(i => $"{i:D6}")
            .First(c => Enumerable.Range(-1, 3).All(away =>
                Totp.Code(Totp.DecodeSecret(secret)!, Totp.Step(server.Clock.GetUtcNow()) + away) != c));

    [Fact]
    public async Task A_passkey_is_added_and_signs_in()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var me = (await admin.GetFromJsonAsync<Status>("/api/status", Ct))!.User!;
        using var key = new SoftAuthenticator(Origin);

        var ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        var options = ceremony.Options;
        Assert.Equal("archieve.example", options.GetProperty("rp").GetProperty("id").GetString());
        Assert.Equal("Archieve", options.GetProperty("rp").GetProperty("name").GetString());
        var user = options.GetProperty("user");
        Assert.Equal(SoftAuthenticator.Encode(me.Id.ToByteArray()), user.GetProperty("id").GetString());
        Assert.Equal("Jens", user.GetProperty("name").GetString());
        Assert.Equal("Jens", user.GetProperty("displayName").GetString());
        Assert.Equal("none", options.GetProperty("attestation").GetString());
        var selection = options.GetProperty("authenticatorSelection");
        Assert.Equal("required", selection.GetProperty("residentKey").GetString());
        Assert.Equal("required", selection.GetProperty("userVerification").GetString());
        var algorithms = options.GetProperty("pubKeyCredParams").EnumerateArray().ToList();
        Assert.Equal([-7, -8, -257], algorithms.Select(a => a.GetProperty("alg").GetInt32()));
        Assert.All(algorithms, a => Assert.Equal("public-key", a.GetProperty("type").GetString()));
        Assert.Empty(options.GetProperty("excludeCredentials").EnumerateArray());

        var added = await AddAsync(admin, ceremony.Token, key.Create(options), "  Mein Laptop  ");
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var passkey = (await added.Content.ReadFromJsonAsync<PasskeyInfo>(Ct))!;
        Assert.Equal("Mein Laptop", passkey.Name);
        Assert.Equal(Origin, passkey.Origin);
        Assert.Null(passkey.LastUsedAt);
        Assert.Equal([passkey], await ListAsync(admin));

        var excluded = (await CeremonyAsync(await AskToAddAsync(admin))).Options.GetProperty("excludeCredentials");
        var known = Assert.Single(excluded.EnumerateArray());
        Assert.Equal(SoftAuthenticator.Encode(key.CredentialId), known.GetProperty("id").GetString());
        Assert.Equal("public-key", known.GetProperty("type").GetString());

        var client = At(server.CreateClient());
        var signIn = await CeremonyAsync(await AskToSignInAsync(client));
        Assert.Equal("archieve.example", signIn.Options.GetProperty("rpId").GetString());
        Assert.Equal("required", signIn.Options.GetProperty("userVerification").GetString());
        Assert.Empty(signIn.Options.GetProperty("allowCredentials").EnumerateArray());
        server.Clock.Advance(TimeSpan.FromMinutes(1));
        var signedIn = await SignInAsync(client, signIn.Token, key.Get(signIn.Options));
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Equal(me.Id, (await signedIn.Content.ReadFromJsonAsync<UserInfo>(Ct))!.Id);
        Assert.Equal(me.Id, (await client.GetFromJsonAsync<Status>("/api/status", Ct))!.User!.Id);
        Assert.Equal(server.Clock.GetUtcNow().UtcDateTime, Assert.Single(await ListAsync(admin)).LastUsedAt);
    }

    [Theory]
    [InlineData(SoftAuthenticator.EdDsa)]
    [InlineData(SoftAuthenticator.Rs256)]
    public async Task Other_algorithms_work_too(int algorithm)
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin, algorithm);
        await RegisterAsync(admin, key);
        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key)).StatusCode);
    }

    [Fact]
    public async Task A_passkey_stands_for_both_factors_but_adding_one_needs_both()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var (secret, recoveryCodes) = await TurnOnTwoFactorAsync(server, admin);
        using var key = new SoftAuthenticator(Origin);

        await RefusedAsync(await AskToAddAsync(admin, "falsch", Code(server, secret)),
            HttpStatusCode.BadRequest, TwoFactorEndpoints.WrongPassword);
        await RefusedAsync(await AskToAddAsync(admin), HttpStatusCode.BadRequest, TwoFactorEndpoints.WrongCode);
        await RegisterAsync(admin, key, code: Code(server, secret));
        // Used up.
        await RefusedAsync(await AskToAddAsync(admin, code: Code(server, secret)),
            HttpStatusCode.BadRequest, TwoFactorEndpoints.WrongCode);
        await CeremonyAsync(await AskToAddAsync(admin, code: recoveryCodes[0]));

        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key)).StatusCode);

        for (var i = 0; i < TwoFactorGuard.MaxAttempts; i++)
            await AskToAddAsync(admin, code: WrongCode(server, secret));
        await RefusedAsync(await AskToAddAsync(admin, code: Code(server, secret)),
            HttpStatusCode.TooManyRequests, TwoFactorEndpoints.Locked);
    }

    [Fact]
    public async Task Adding_needs_the_password()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        foreach (var password in new[] { null, "", "falsches Passwort" })
            await RefusedAsync(await AskToAddAsync(admin, password),
                HttpStatusCode.BadRequest, TwoFactorEndpoints.WrongPassword);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("http://archieve.example")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("https://192.168.1.2")]
    [InlineData("https://[::1]:8443")]
    [InlineData("https://[fe80::1]")]
    [InlineData("https://archieve.example/pfad")]
    [InlineData("https://jens@archieve.example")]
    [InlineData("ftp://archieve.example")]
    public async Task Without_https_and_a_name_there_are_no_passkeys(string? origin)
    {
        await using var server = new TestServer();
        var admin = At(await server.CreateAdminAsync(), origin);
        await RefusedAsync(await AskToAddAsync(admin), HttpStatusCode.BadRequest, PasskeyEndpoints.NotPossible);
        await RefusedAsync(await AddAsync(admin, "x", null), HttpStatusCode.BadRequest, PasskeyEndpoints.NotPossible);
        var client = At(server.CreateClient(), origin);
        await RefusedAsync(await AskToSignInAsync(client), HttpStatusCode.BadRequest, PasskeyEndpoints.NotPossible);
        await RefusedAsync(await SignInAsync(client, "x", null), HttpStatusCode.BadRequest, PasskeyEndpoints.NotPossible);
    }

    [Theory]
    [InlineData("http://localhost:8080", "localhost")]
    [InlineData("https://spiele.heim.example:8443", "spiele.heim.example")]
    public async Task Localhost_and_ports_work(string origin, string rpId)
    {
        await using var server = new TestServer();
        var admin = At(await server.CreateAdminAsync(), origin);
        using var key = new SoftAuthenticator(origin);
        var ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        Assert.Equal(rpId, ceremony.Options.GetProperty("rp").GetProperty("id").GetString());
        var added = await AddAsync(admin, ceremony.Token, key.Create(ceremony.Options));
        Assert.Equal(origin, (await added.Content.ReadFromJsonAsync<PasskeyInfo>(Ct))!.Origin);
        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key)).StatusCode);
    }

    [Fact]
    public async Task A_token_works_once_and_only_for_what_it_was_made_for()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        At(member);
        using var key = new SoftAuthenticator(Origin);
        using var second = new SoftAuthenticator(Origin);

        var ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        var credential = key.Create(ceremony.Options);
        // Somebody else's, which uses it up.
        await RefusedAsync(await AddAsync(member, ceremony.Token, credential.DeepClone()),
            HttpStatusCode.BadRequest, PasskeyEndpoints.TooSlow);
        await RefusedAsync(await AddAsync(admin, ceremony.Token, credential),
            HttpStatusCode.BadRequest, PasskeyEndpoints.TooSlow);

        // Used up even by a failed check.
        ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        await RefusedAsync(
            await AddAsync(admin, ceremony.Token, key.Create(ceremony.Options, new Tamper { UserVerified = false })),
            HttpStatusCode.BadRequest, PasskeyEndpoints.Unverified);
        await RefusedAsync(await AddAsync(admin, ceremony.Token, key.Create(ceremony.Options)),
            HttpStatusCode.BadRequest, PasskeyEndpoints.TooSlow);

        // From another address.
        ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        await RefusedAsync(
            await AddAsync(At(admin, "https://other.example"), ceremony.Token, key.Create(ceremony.Options)),
            HttpStatusCode.BadRequest, PasskeyEndpoints.TooSlow);
        At(admin);

        // A sign-in token does not register, and the other way round.
        var client = At(server.CreateClient());
        var signIn = await CeremonyAsync(await AskToSignInAsync(client));
        ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        await RefusedAsync(await AddAsync(admin, signIn.Token, key.Create(ceremony.Options)),
            HttpStatusCode.BadRequest, PasskeyEndpoints.TooSlow);
        await RefusedAsync(await SignInAsync(client, ceremony.Token, key.Get(signIn.Options)),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.TooSlow);

        await RegisterAsync(admin, second);
        signIn = await CeremonyAsync(await AskToSignInAsync(client));
        var answer = second.Get(signIn.Options);
        await RefusedAsync(
            await SignInAsync(At(server.CreateClient(), "https://other.example"), signIn.Token, answer.DeepClone()),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.TooSlow);
        signIn = await CeremonyAsync(await AskToSignInAsync(client));
        answer = second.Get(signIn.Options);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, signIn.Token, answer.DeepClone())).StatusCode);
        await RefusedAsync(await SignInAsync(At(server.CreateClient()), signIn.Token, answer),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.TooSlow);
    }

    [Fact]
    public async Task Tokens_expire()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);
        using var late = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);

        var client = At(server.CreateClient());
        var add = await CeremonyAsync(await AskToAddAsync(admin));
        var signIn = await CeremonyAsync(await AskToSignInAsync(client));
        server.Clock.Advance(PasskeyChallenges.Lifetime);

        await RefusedAsync(await AddAsync(admin, add.Token, late.Create(add.Options)),
            HttpStatusCode.BadRequest, PasskeyEndpoints.TooSlow);
        await RefusedAsync(await SignInAsync(client, signIn.Token, key.Get(signIn.Options)),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.TooSlow);
    }

    [Fact]
    public void The_oldest_challenge_of_its_kind_goes_when_there_are_too_many()
    {
        var clock = new TestClock();
        var challenges = new PasskeyChallenges(clock);
        var signIn = new PasskeySignIn(Origin, null!);
        var creation = new PasskeyCreation(Origin, Guid.NewGuid(), null!);
        var kept = challenges.Add(creation);
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = challenges.Add(signIn);
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = challenges.Add(signIn);
        clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 2; i <= PasskeyChallenges.MaxOpen; i++)
            challenges.Add(signIn);

        Assert.Null(challenges.Take(first));
        Assert.NotNull(challenges.Take(second));
        Assert.Null(challenges.Take(second));
        Assert.Null(challenges.Take(null));
        Assert.NotNull(challenges.Take(kept));

        // And new passkeys push out only each other.
        var waiting = challenges.Add(signIn);
        var oldest = challenges.Add(creation);
        clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < PasskeyChallenges.MaxOpen; i++)
            challenges.Add(creation);
        Assert.Null(challenges.Take(oldest));
        Assert.NotNull(challenges.Take(waiting));
    }

    [Fact]
    public async Task A_new_passkey_has_to_pass_every_check()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);

        Tamper[] tampers =
        [
            new() { Origin = "https://evil.example" },
            new() { Challenge = new byte[32] },
            new() { RpId = "evil.example" },
            new() { UserVerified = false },
        ];
        foreach (var tamper in tampers)
        {
            var ceremony = await CeremonyAsync(await AskToAddAsync(admin));
            await RefusedAsync(await AddAsync(admin, ceremony.Token, key.Create(ceremony.Options, tamper)),
                HttpStatusCode.BadRequest, PasskeyEndpoints.Unverified);
        }
        Assert.Empty(await ListAsync(admin));
    }

    [Fact]
    public async Task A_sign_in_has_to_pass_every_check()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var (_, mia) = await server.CreateMemberAsync(admin, "Mia");
        using var key = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);

        Tamper[] tampers =
        [
            new() { Origin = "https://evil.example" },
            new() { Challenge = new byte[32] },
            new() { RpId = "evil.example" },
            new() { UserVerified = false },
            new() { BreakSignature = true },
            new() { UserHandle = mia.Id.ToByteArray() },
        ];
        foreach (var tamper in tampers)
            await RefusedAsync(await UseAsync(server, key, tamper), HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        Assert.Null(Assert.Single(await ListAsync(admin)).LastUsedAt);

        using var stranger = new SoftAuthenticator(Origin);
        await RefusedAsync(await UseAsync(server, stranger), HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key)).StatusCode);
    }

    [Fact]
    public async Task A_counter_that_goes_back_is_refused()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);
        using var counterless = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);

        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key, new Tamper { SignCount = 7 })).StatusCode);
        foreach (var count in new uint[] { 7, 3, 0 })
            await RefusedAsync(await UseAsync(server, key, new Tamper { SignCount = count }),
                HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key, new Tamper { SignCount = 8 })).StatusCode);

        // Many authenticators always say 0.
        var ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        var credential = counterless.Create(ceremony.Options, new Tamper { SignCount = 0 });
        Assert.Equal(HttpStatusCode.OK, (await AddAsync(admin, ceremony.Token, credential)).StatusCode);
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.OK,
                (await UseAsync(server, counterless, new Tamper { SignCount = 0 })).StatusCode);
    }

    [Fact]
    public async Task A_passkey_is_known_only_once()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        At(member);
        using var key = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);

        foreach (var client in new[] { admin, member })
        {
            var ceremony = await CeremonyAsync(await AskToAddAsync(client));
            await RefusedAsync(await AddAsync(client, ceremony.Token, key.Create(ceremony.Options)),
                HttpStatusCode.Conflict, "Diesen Passkey gibt es schon.");
        }
    }

    [Fact]
    public async Task There_are_at_most_twenty_passkeys()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var early = await CeremonyAsync(await AskToAddAsync(admin));
        for (var i = 0; i < Passkey.MaxPerUser; i++)
        {
            using var key = new SoftAuthenticator(Origin);
            await RegisterAsync(admin, key);
        }

        const string full = "Mehr als 20 Passkeys gehen nicht. Lösche zuerst einen.";
        await RefusedAsync(await AskToAddAsync(admin), HttpStatusCode.Conflict, full);
        using var late = new SoftAuthenticator(Origin);
        await RefusedAsync(await AddAsync(admin, early.Token, late.Create(early.Options)), HttpStatusCode.Conflict, full);
        Assert.Equal(Passkey.MaxPerUser, (await ListAsync(admin)).Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("12345678901234567890123456789012345678901")]
    [InlineData("zwei\nZeilen")]
    public async Task A_bad_name_does_not_use_up_the_token(string? name)
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);
        var ceremony = await CeremonyAsync(await AskToAddAsync(admin));
        var credential = key.Create(ceremony.Options);

        await RefusedAsync(await AddAsync(admin, ceremony.Token, credential.DeepClone(), name),
            HttpStatusCode.BadRequest, "Der Name muss 1 bis 40 Zeichen lang sein.");
        Assert.Equal(HttpStatusCode.OK,
            (await AddAsync(admin, ceremony.Token, credential, new string('a', 40))).StatusCode);
    }

    [Fact]
    public async Task A_passkey_works_only_under_the_name_it_was_made_for()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);

        const string other = "https://other.example";
        var client = At(server.CreateClient(), other);
        var ceremony = await CeremonyAsync(await AskToSignInAsync(client));
        // Even an answer that is right for the other name.
        var answer = key.Get(ceremony.Options, new Tamper { Origin = other });
        await RefusedAsync(await SignInAsync(client, ceremony.Token, answer),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);

        var options = (await CeremonyAsync(await AskToAddAsync(At(admin, other)))).Options;
        Assert.Empty(options.GetProperty("excludeCredentials").EnumerateArray());
    }

    [Fact]
    public async Task Another_port_of_the_same_host_cannot_pass_a_sign_in_on()
    {
        using var logs = new Logs();
        await using var server = new TestServer(logs: logs);
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);
        Assert.Contains((LogLevel.Information, "Passkey added for \"Jens\"."), logs.Entries);

        // The other page asks the server itself, lets the browser sign for the same RP ID and passes that on.
        const string other = Origin + ":9000";
        var relay = At(server.CreateClient(), other);
        var ceremony = await CeremonyAsync(await AskToSignInAsync(relay));
        Assert.Equal("archieve.example", ceremony.Options.GetProperty("rpId").GetString());
        await RefusedAsync(await SignInAsync(relay, ceremony.Token, key.Get(ceremony.Options, new Tamper { Origin = other })),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("\"Jens\""));

        // Claiming the right origin does not help, the browser has written the other one into what is signed.
        await RefusedAsync(await UseAsync(server, key, new Tamper { Origin = other }),
            HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        Assert.Equal(2, logs.Entries.Count(e => e.Level == LogLevel.Warning));

        // The authenticator would replace the passkey, so it is still excluded there.
        var options = (await CeremonyAsync(await AskToAddAsync(At(admin, other)))).Options;
        Assert.Single(options.GetProperty("excludeCredentials").EnumerateArray());
    }

    [Fact]
    public async Task Everybody_sees_and_deletes_only_their_own()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        At(member);
        using var first = new SoftAuthenticator(Origin);
        using var second = new SoftAuthenticator(Origin);
        using var hers = new SoftAuthenticator(Origin);
        var older = await RegisterAsync(admin, first, "Alt");
        server.Clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await RegisterAsync(admin, second, "Neu");
        var mias = await RegisterAsync(member, hers);

        Assert.Equal([newer, older], await ListAsync(admin));
        Assert.Equal([mias], await ListAsync(member));

        const string gone = "Diesen Passkey gibt es nicht mehr.";
        await RefusedAsync(await admin.DeleteAsync($"/api/account/passkeys/{mias.Id}", Ct), HttpStatusCode.NotFound, gone);
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.DeleteAsync($"/api/account/passkeys/{older.Id}", Ct)).StatusCode);
        await RefusedAsync(await admin.DeleteAsync($"/api/account/passkeys/{older.Id}", Ct), HttpStatusCode.NotFound, gone);
        await RefusedAsync(await UseAsync(server, first), HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, hers)).StatusCode);
    }

    [Fact]
    public async Task Passkeys_stay_until_the_user_is_deleted()
    {
        await using var server = new TestServer();
        var admin = await AdminAsync(server);
        var (member, mia) = await server.CreateMemberAsync(admin, "Mia");
        At(member);
        using var key = new SoftAuthenticator(Origin);
        await RegisterAsync(member, key);
        await TurnOnTwoFactorAsync(server, member);

        var changed = await member.PutAsJsonAsync(
            "/api/account/password", new PasswordChange(TestServer.Password, "ein ganz neues Passwort"), Ct);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{mia.Id}/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await UseAsync(server, key)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{mia.Id}", Ct)).StatusCode);
        await RefusedAsync(await UseAsync(server, key), HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        using var scope = server.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<ArchieveDb>().Passkeys);
    }

    [Fact]
    public async Task Broken_bodies_are_never_a_server_error()
    {
        // As in the container. While developing, ASP.NET throws on a body that it cannot read.
        await using var server = new TestServer(environment: "Production");
        var admin = await AdminAsync(server);
        using var key = new SoftAuthenticator(Origin);
        await RegisterAsync(admin, key);
        var client = At(server.CreateClient());

        foreach (var url in new[] { "/api/account/passkeys/options", "/api/account/passkeys", "/api/login/passkey" })
            foreach (var body in new[] { "", "{", "null", "[]", "{}", "{\"token\":5}" })
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                var response = await (url.Contains("login") ? client : admin).PostAsync(url, content, Ct);
                Assert.True(
                    response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized,
                    $"{url} {body}: {response.StatusCode}");
            }

        using var fresh = new SoftAuthenticator(Origin);
        foreach (var broken in Broken(attestation: true))
        {
            var add = await CeremonyAsync(await AskToAddAsync(admin));
            await RefusedAsync(await AddAsync(admin, add.Token, broken(fresh.Create(add.Options))),
                HttpStatusCode.BadRequest, PasskeyEndpoints.Unverified);
        }
        foreach (var broken in Broken(attestation: false))
        {
            var signIn = await CeremonyAsync(await AskToSignInAsync(client));
            await RefusedAsync(await SignInAsync(client, signIn.Token, broken(key.Get(signIn.Options))),
                HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        }
        Assert.Single(await ListAsync(admin));
    }

    /// <summary>Ways to break one thing of a right answer.</summary>
    private static List<Func<JsonObject, JsonNode?>> Broken(bool attestation)
    {
        List<Func<JsonObject, JsonNode?>> all =
        [
            _ => null, _ => JsonValue.Create("x"), _ => JsonValue.Create(5), _ => new JsonArray(), _ => new JsonObject(),
        ];

        void With(Action<JsonObject> change) => all.Add(answer =>
        {
            change(answer);
            return answer;
        });

        // The user handle may be missing, and transports do not matter.
        string[] parts = attestation
            ? ["clientDataJSON", "attestationObject"]
            : ["clientDataJSON", "authenticatorData", "signature"];
        var garbage = new JsonNode?[] { null, "", "!!!", "AAAA", 5, SoftAuthenticator.Encode(new byte[37]) };
        foreach (var value in garbage)
        {
            foreach (var part in parts)
                With(c => c["response"]![part] = value?.DeepClone());
            With(c => c["rawId"] = value?.DeepClone());
        }
        With(c => c["response"] = null);
        With(c => c["type"] = "password");
        if (attestation)
        {
            foreach (var broken in BrokenAttestations())
                With(c => c["response"]!["attestationObject"] = broken);
        }
        else
        {
            foreach (var broken in BrokenAuthData())
                With(c => c["response"]!["authenticatorData"] = SoftAuthenticator.Encode(broken));
        }
        return all;
    }

    /// <summary>Authenticator data that breaks off, or has a public key that makes no sense.</summary>
    private static IEnumerable<byte[]> BrokenAuthData()
    {
        // The right hash and the flags for user present, verified and "a credential follows".
        byte[] head = [.. SHA256.HashData("archieve.example"u8), 0x45, 0, 0, 0, 1];
        byte[] credential = [.. head, .. new byte[16], 0, 4, 1, 2, 3, 4];

        yield return head[..36];
        yield return head;
        yield return [.. head, .. new byte[10]];
        // An ID that is longer than the rest, and longer than any may be.
        yield return [.. head, .. new byte[16], 0, 200, 1, 2, 3];
        yield return [.. head, .. new byte[16], 0xFF, 0xFF, 1, 2, 3];
        // No key, half a key, no map.
        yield return credential;
        yield return [.. credential, 0xA5, 0x01, 0x02];
        yield return [.. credential, 0x05];

        var x = new byte[32];
        (int, object)[][] keys =
        [
            [],
            [(1, 2)],
            [(1, 99), (3, -7)],
            [(1, 2), (3, -7)],
            [(1, 2), (3, -7), (-1, 1), (-2, new byte[5]), (-3, x)],
            [(1, 2), (3, -7), (-1, "P-256"), (-2, x), (-3, x)],
            // Not a point of the curve.
            [(1, 2), (3, -7), (-1, 1), (-2, x), (-3, x)],
            [(1, 3), (3, -257)],
            [(1, 3), (3, -257), (-1, 5), (-2, 5)],
            [(1, 1), (3, -8), (-1, 6), (-2, new byte[3])],
        ];
        foreach (var key in keys)
        {
            var cbor = new CborWriter();
            cbor.WriteStartMap(key.Length);
            foreach (var (label, value) in key)
            {
                cbor.WriteInt32(label);
                if (value is byte[] bytes)
                    cbor.WriteByteString(bytes);
                else if (value is string text)
                    cbor.WriteTextString(text);
                else
                    cbor.WriteInt32((int)value);
            }
            cbor.WriteEndMap();
            yield return [.. credential, .. cbor.Encode()];
        }
    }

    private static string Attestation(string format, byte[] authData, bool statement)
    {
        var cbor = new CborWriter();
        cbor.WriteStartMap(3);
        cbor.WriteTextString("fmt");
        cbor.WriteTextString(format);
        cbor.WriteTextString("attStmt");
        cbor.WriteStartMap(statement ? 1 : 0);
        if (statement)
        {
            cbor.WriteTextString("x5c");
            cbor.WriteInt32(1);
        }
        cbor.WriteEndMap();
        cbor.WriteTextString("authData");
        cbor.WriteByteString(authData);
        cbor.WriteEndMap();
        return SoftAuthenticator.Encode(cbor.Encode());
    }

    private static IEnumerable<string> BrokenAttestations()
    {
        // Nested far too deeply, then formats that do not exist or have a statement that makes no sense.
        yield return SoftAuthenticator.Encode([.. Enumerable.Repeat((byte)0x81, 100_000), 0x00]);
        foreach (var format in new[] { "unknown", "packed", "tpm", "fido-u2f", "apple", "android-key" })
            yield return Attestation(format, new byte[37], statement: true);
        foreach (var authData in BrokenAuthData())
            yield return Attestation("none", authData, statement: false);
    }

    [Theory]
    [InlineData("GET", "/api/account/passkeys")]
    [InlineData("POST", "/api/account/passkeys/options")]
    [InlineData("POST", "/api/account/passkeys")]
    [InlineData("DELETE", "/api/account/passkeys/00000000-0000-0000-0000-000000000001")]
    public async Task Strangers_are_refused(string method, string url)
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = JsonContent.Create(new { }) };
        var response = await At(server.CreateClient()).SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/login/passkey/options")]
    [InlineData("/api/login/passkey")]
    [InlineData("/api/account/passkeys/options")]
    public async Task Attempts_are_limited(string url)
    {
        await using var server = new TestServer(attemptsPerMinute: 3);
        var admin = await AdminAsync(server);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            statuses.Add((await admin.PostAsJsonAsync(url, new { }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }
}
