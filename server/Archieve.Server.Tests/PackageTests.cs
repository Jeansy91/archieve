using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Xunit;

namespace Archieve.Server.Tests;

public class PackageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The address of a game with these files, each one a day newer than the one before.</summary>
    private static async Task<(HttpClient Client, string Url)> AddGameAsync(TestServer server, params string[] files)
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var name in files)
        {
            var file = Path.Combine(server.Games, "Balatro (2024)", name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, name);
            File.SetLastWriteTimeUtc(file, day = day.AddDays(1));
        }
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        var game = Assert.Single((await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games);
        return (admin, $"/api/games/{game.Id}");
    }

    private static async Task<GameContent> ReadAsync(params string[] files)
    {
        await using var server = new TestServer();
        var (client, url) = await AddGameAsync(server, files);
        return (await client.GetFromJsonAsync<GameContent>($"{url}/versions", Ct))!;
    }

    [Theory]
    [InlineData("v1.0.1o.7z", "v1.0.1o", null, "windows")]
    [InlineData("update-7.7z", "update-7", null, "windows")]
    [InlineData("b25839.ZIP", "b25839", null, "windows")]
    [InlineData("v1.2-linux.7z", "v1.2", null, "linux")]
    [InlineData("V1.2-MAC.zip", "V1.2", null, "mac")]
    [InlineData("v1.1-to-v1.2.7z", "v1.2", "v1.1", "windows")]
    [InlineData("update-6-to-update-7-linux.zip", "update-7", "update-6", "linux")]
    [InlineData("Way-to-Go.7z", "Way-to-Go", null, "windows")]
    public async Task The_name_tells_version_update_and_system(string file, string version, string? from, string system)
    {
        var package = Assert.Single((await ReadAsync(file)).Packages);
        Assert.Equal((file, version, from, system, true), (package.Name, package.Version, package.From, package.System, package.IsArchive));
    }

    [Fact]
    public async Task Updates_lead_to_the_newest_version_even_if_an_older_file_is_dated_later()
    {
        var versions = (await ReadAsync("v1.1-to-v1.2.7z", "V1.2-to-v1.3.7z", "v1.1.7z", "v9-to-v10.7z")).Versions;

        Assert.Equal(["v1.3", "v1.1", "v1.2"], versions.Select(v => v.Version));
        Assert.Equal([true, false, false], versions.Select(v => v.IsNewest));
        Assert.Equal(["v1.1.7z", "v1.1-to-v1.2.7z", "V1.2-to-v1.3.7z"], versions[0].Packages);
    }

    [Fact]
    public async Task A_complete_version_is_preferred_to_updates_and_each_system_has_its_own_newest()
    {
        var versions = (await ReadAsync("v1.1.7z", "v1.1-to-v1.2.7z", "v1.2.7z", "v1.1-linux.7z")).Versions;

        Assert.Equal(
            [("v1.2", "windows", "v1.2.7z"), ("v1.1", "linux", "v1.1-linux.7z")],
            versions.Where(v => v.IsNewest).Select(v => (v.Version, v.System, Assert.Single(v.Packages))));
    }

    [Fact]
    public async Task Updates_that_lead_in_circles_do_no_harm()
    {
        var versions = (await ReadAsync("v1.7z", "v1-to-v2.7z", "v2-to-v1.7z", "v1-to-v1.7z")).Versions;
        Assert.Equal(2, versions.Count);
        Assert.Single(versions, v => v.IsNewest);
    }

    [Fact]
    public async Task Unpacked_versions_work_like_archives()
    {
        await using var server = new TestServer();
        var (client, url) = await AddGameAsync(
            server, "v1.0/game.exe", "v1.0/Crack/readme.txt", "v1.0-to-v1.1/daten/neu.pak", "Balatro - Soundtrack/1.mp3");

        var content = (await client.GetFromJsonAsync<GameContent>($"{url}/versions", Ct))!;
        Assert.Equal(["v1.0", "v1.0-to-v1.1"], content.Versions[0].Packages);
        var files = (await client.GetFromJsonAsync<GameFileList>($"{url}/files?package=v1.0-to-v1.1", Ct))!;
        Assert.Equal("daten/neu.pak", Assert.Single(files.Files).Path);
        Assert.Equal("v1.0/game.exe", await client.GetStringAsync($"{url}/file?package=v1.0&path=game.exe", Ct));
    }

    [Fact]
    public async Task A_game_directly_in_its_folder_is_found_without_its_extras()
    {
        await using var server = new TestServer();
        var (client, url) = await AddGameAsync(
            server, "balatro.exe", "setup.exe", "disc1/a.pak", "Balatro - Handbuch/handbuch.pdf", "Crack/balatro.exe");

        var version = Assert.Single((await client.GetFromJsonAsync<GameContent>($"{url}/versions", Ct))!.Versions);
        Assert.Equal((null, ""), (version.Version, Assert.Single(version.Packages)));
        var files = (await client.GetFromJsonAsync<GameFileList>($"{url}/files", Ct))!.Files;
        Assert.Equal(["balatro.exe", "disc1/a.pak", "setup.exe"], files.Select(f => f.Path));
    }

    [Theory]
    [InlineData("Balatro.iso", "autorun.exe")]
    [InlineData("Setup.exe", "data.arc")]
    [InlineData("Balatro - Setup - v1.0_(64bit)_(123).exe", "Balatro - DLC - Karten - v1.0.exe")]
    [InlineData("Installer/balatro.exe", "Crack/balatro.exe")]
    [InlineData("Balatro - Soundtrack.zip", "liesmich.txt")]
    public async Task Discs_and_installers_are_no_version_yet(string first, string second)
    {
        Assert.Empty((await ReadAsync(first, second)).Versions);
    }

    [Fact]
    public async Task Versions_are_for_members_and_need_the_drive()
    {
        await using var server = new TestServer();
        var (client, url) = await AddGameAsync(server, "v1.7z");
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync($"{url}/versions", Ct)).StatusCode);

        Directory.Delete(Path.Combine(server.Games, "Balatro (2024)"), recursive: true);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{url}/versions", Ct)).StatusCode);
    }
}
