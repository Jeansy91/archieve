using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Library;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Archieve.Server.Tests;

/// <summary>The real server with its own empty database and a clock the test can move.</summary>
/// <param name="web">Answers in place of the cover websites. Tests never reach the real ones.</param>
/// <param name="network">Leaves the real HTTP handlers in place, only for tests with a server of their own.</param>
public sealed class TestServer(
    int attemptsPerMinute = 1000, FakeWeb? web = null, IDescriptionWriter? writer = null, bool network = false,
    ILoggerProvider? logs = null)
    : WebApplicationFactory<Program>
{
    public const string Password = "ein gutes Passwort";

    private readonly FakeWeb _web = web ?? new FakeWeb();
    private readonly string _data = Directory.CreateTempSubdirectory("archieve-test-").FullName;

    public string Games { get; } = Directory.CreateTempSubdirectory("archieve-games-").FullName;

    /// <summary>Does not exist until a test creates it.</summary>
    public string MoreGames => Games + "-more";

    /// <summary>Holds the installer of the Windows client. Does not exist until a test creates it.</summary>
    public string Client => Games + "-client";

    public TestClock Clock { get; } = new();

    public string Data => _data;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ARCHIEVE_DATA", _data);
        builder.UseSetting("ARCHIEVE_GAMES", Games);
        builder.UseSetting("ARCHIEVE_MORE_GAMES", MoreGames);
        builder.UseSetting("ARCHIEVE_CLIENT", Client);
        builder.UseSetting("ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE", attemptsPerMinute.ToString());
        builder.UseSetting("ARCHIEVE_STEAMGRIDDB_KEY", FakeWeb.Key);
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            // The real limit runs on real time and would hold up the tests.
            s.AddSingleton(_ => new WikimediaLimit(100_000, TimeSpan.FromSeconds(1), 0));
            if (writer is not null)
                s.AddSingleton(writer);
            if (logs is not null)
                s.AddLogging(l => l.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            if (!network)
                s.ConfigureHttpClientDefaults(c => c.ConfigurePrimaryHttpMessageHandler(() => _web));
        });
    }

    /// <summary>Test clients mark their requests like the web UI does.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(OwnRequests.Header, "1");
    }

    /// <summary>A setup with the token that the server has written to its log.</summary>
    public RegisterRequest Setup(string? name, string? password = Password) =>
        new(Services.GetRequiredService<SetupToken>().Value, name, password);

    public async Task<HttpClient> CreateAdminAsync(string name = "Jens")
    {
        var client = CreateClient();
        (await client.PostAsJsonAsync("/api/setup", Setup(name))).EnsureSuccessStatusCode();
        return client;
    }

    public static async Task<NewInvite> InviteAsync(HttpClient admin)
    {
        var response = await admin.PostAsync("/api/invites", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<NewInvite>())!;
    }

    public async Task<(HttpClient Client, UserInfo User)> CreateMemberAsync(HttpClient admin, string name)
    {
        var invite = await InviteAsync(admin);
        var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/register", new RegisterRequest(invite.Token, name, Password));
        response.EnsureSuccessStatusCode();
        return (client, (await response.Content.ReadFromJsonAsync<UserInfo>())!);
    }

    /// <summary>A scan returns while covers and "game.nfo" files are still being written into the game folders.</summary>
    public static async Task<LibraryInfo> WaitForBackgroundAsync(HttpClient client)
    {
        var ct = TestContext.Current.CancellationToken;
        while (true)
        {
            var library = (await client.GetFromJsonAsync<LibraryInfo>("/api/library", ct))!;
            if (!library.CoversLoading)
                return library;
            await Task.Delay(20, ct);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
        foreach (var folder in new[] { Games, MoreGames, Client }.Where(Directory.Exists))
            Directory.Delete(folder, recursive: true);
    }
}

public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => _now += by;
    public override DateTimeOffset GetUtcNow() => _now;
}
