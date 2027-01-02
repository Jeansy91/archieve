using System.Formats.Cbor;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

public class PasskeyTests
{
    private const string Origin = "https://archieve.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        Assert.Equal("archieve.example", passkey.RpId);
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
        Assert.Equal(rpId, (await RegisterAsync(admin, key)).RpId);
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
    public void The_oldest_challenge_goes_when_there_are_too_many()
    {
        var clock = new TestClock();
        var challenges = new PasskeyChallenges(clock);
        var challenge = new PasskeySignIn(Origin, null!);
        var first = challenges.Add(challenge);
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = challenges.Add(challenge);
        clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 2; i <= PasskeyChallenges.MaxOpen; i++)
            challenges.Add(challenge);

        Assert.Null(challenges.Take(first));
        Assert.NotNull(challenges.Take(second));
        Assert.Null(challenges.Take(second));
        Assert.Null(challenges.Take(null));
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

        var add = await CeremonyAsync(await AskToAddAsync(admin));
        var signIn = await CeremonyAsync(await AskToSignInAsync(client));
        using var fresh = new SoftAuthenticator(Origin);
        foreach (var broken in Broken(fresh.Create(add.Options)))
        {
            add = await CeremonyAsync(await AskToAddAsync(admin));
            await RefusedAsync(await AddAsync(admin, add.Token, broken),
                HttpStatusCode.BadRequest, PasskeyEndpoints.Unverified);
        }
        foreach (var broken in Broken(key.Get(signIn.Options)))
        {
            signIn = await CeremonyAsync(await AskToSignInAsync(client));
            await RefusedAsync(await SignInAsync(client, signIn.Token, broken),
                HttpStatusCode.Unauthorized, PasskeyEndpoints.Unknown);
        }
        Assert.Single(await ListAsync(admin));
    }

    /// <summary>A right answer with one thing broken at a time.</summary>
    private static List<JsonNode?> Broken(JsonObject answer)
    {
        List<JsonNode?> all = [null, JsonValue.Create("x"), JsonValue.Create(5), new JsonArray(), new JsonObject()];

        JsonObject With(Action<JsonObject> change)
        {
            var copy = answer.DeepClone().AsObject();
            change(copy);
            return copy;
        }

        var garbage = new JsonNode?[] { null, "", "!!!", "AAAA", 5, SoftAuthenticator.Encode(new byte[37]) };
        foreach (var value in garbage)
        {
            all.AddRange(answer["response"]!.AsObject()
                .Select(p => p.Key)
                // The user handle may be missing, and transports do not matter.
                .Where(name => name is not ("userHandle" or "transports"))
                .Select(name => With(c => c["response"]![name] = value?.DeepClone())));
            all.Add(With(c => c["rawId"] = value?.DeepClone()));
        }
        all.Add(With(c => c["response"] = null));
        all.Add(With(c => c["type"] = "password"));
        if (answer["response"]!["attestationObject"] is not null)
            all.AddRange(BrokenAttestations().Select(a => With(c => c["response"]!["attestationObject"] = a)));
        return all;
    }

    private static IEnumerable<string> BrokenAttestations()
    {
        // Nested far too deeply, then a format that does not exist and one with a statement that makes no sense.
        yield return SoftAuthenticator.Encode([.. Enumerable.Repeat((byte)0x81, 100_000), 0x00]);
        foreach (var format in new[] { "unknown", "packed", "tpm", "fido-u2f", "apple", "android-key" })
        {
            var cbor = new CborWriter();
            cbor.WriteStartMap(3);
            cbor.WriteTextString("fmt");
            cbor.WriteTextString(format);
            cbor.WriteTextString("attStmt");
            cbor.WriteStartMap(1);
            cbor.WriteTextString("x5c");
            cbor.WriteInt32(1);
            cbor.WriteEndMap();
            cbor.WriteTextString("authData");
            cbor.WriteByteString(new byte[37]);
            cbor.WriteEndMap();
            yield return SoftAuthenticator.Encode(cbor.Encode());
        }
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
