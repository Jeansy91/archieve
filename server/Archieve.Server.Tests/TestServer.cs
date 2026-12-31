using System.Net.Http.Json;
using Archieve.Server.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Archieve.Server.Tests;

/// <summary>The real server with its own empty database and a clock the test can move.</summary>
public sealed class TestServer(int attemptsPerMinute = 1000) : WebApplicationFactory<Program>
{
    public const string Password = "ein gutes Passwort";

    private readonly string _data = Directory.CreateTempSubdirectory("archieve-test-").FullName;

    public string Games { get; } = Directory.CreateTempSubdirectory("archieve-games-").FullName;

    public TestClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ARCHIEVE_DATA", _data);
        builder.UseSetting("ARCHIEVE_GAMES", Games);
        builder.UseSetting("ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE", attemptsPerMinute.ToString());
        builder.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Clock));
    }

    public async Task<HttpClient> CreateAdminAsync(string name = "Jens")
    {
        var client = CreateClient();
        (await client.PostAsJsonAsync("/api/setup", new Credentials(name, Password))).EnsureSuccessStatusCode();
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

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
        if (Directory.Exists(Games))
            Directory.Delete(Games, recursive: true);
    }
}

public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => _now += by;
    public override DateTimeOffset GetUtcNow() => _now;
}
