using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Xunit;

namespace Archieve.Server.Tests;

public class DownloadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Write(TestServer server, string path, string text)
    {
        var file = Path.Combine(server.Games, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    /// <summary>Scans the folder and returns the address of its only game for a member, not an admin.</summary>
    private static async Task<(HttpClient Member, string Url)> ScanAsync(TestServer server)
    {
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        var game = Assert.Single((await member.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games);
        return (member, $"/api/games/{game.Id}");
    }

    private static string FileUrl(string game, string path, string package = "") =>
        $"{game}/file?package={Uri.EscapeDataString(package)}&path={Uri.EscapeDataString(path)}";

    [Fact]
    public async Task Every_listed_file_can_be_downloaded()
    {
        await using var server = new TestServer();
        Write(server, "Portal/portal.exe", "programm");
        Write(server, "Portal/daten/Größe #1 100%.pak", "inhalt");
        Write(server, "Portal/leer.txt", "");
        var (member, game) = await ScanAsync(server);

        var list = (await member.GetFromJsonAsync<GameFileList>($"{game}/files", Ct))!;
        Assert.Equal(14, list.Size);
        Assert.Equal(
            [("daten/Größe #1 100%.pak", 6L), ("leer.txt", 0L), ("portal.exe", 8L)], list.Files.Select(f => (f.Path, f.Size)));

        Assert.Equal("inhalt", await member.GetStringAsync(FileUrl(game, list.Files[0].Path), Ct));
        Assert.Equal("", await member.GetStringAsync(FileUrl(game, list.Files[1].Path), Ct));
        var response = await member.GetAsync(FileUrl(game, list.Files[2].Path), Ct);
        Assert.Equal("programm", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal($"\"{list.Files[2].Version}\"", response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task An_interrupted_download_goes_on_unless_the_file_has_changed()
    {
        await using var server = new TestServer();
        Write(server, "Portal/portal.exe", "0123456789");
        var (member, game) = await ScanAsync(server);
        var url = FileUrl(game, "portal.exe");
        var version = (await member.GetAsync(url, Ct)).Headers.ETag!;

        async Task<(HttpStatusCode, string)> ContinueAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(4, null);
            request.Headers.IfRange = new RangeConditionHeaderValue(version);
            var response = await member.SendAsync(request, Ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Equal((HttpStatusCode.PartialContent, "456789"), await ContinueAsync());
        Write(server, "Portal/portal.exe", "neue Fassung");
        Assert.Equal((HttpStatusCode.OK, "neue Fassung"), await ContinueAsync());
    }

    [Fact]
    public async Task An_archive_is_a_single_file()
    {
        await using var server = new TestServer();
        Write(server, "Portal.7z", "gepackt");
        Write(server, "Portal.txt", "gehört nicht dazu");
        var (member, game) = await ScanAsync(server);

        var package = Assert.Single((await member.GetFromJsonAsync<GameContent>($"{game}/versions", Ct))!.Packages);
        Assert.Equal(("Portal.7z", true), (package.Name, package.IsArchive));
        var list = (await member.GetFromJsonAsync<GameFileList>($"{game}/files?package=Portal.7z", Ct))!;
        Assert.Equal("Portal.7z", Assert.Single(list.Files).Path);
        Assert.Equal("gepackt", await member.GetStringAsync(FileUrl(game, "Portal.7z", "Portal.7z"), Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(FileUrl(game, "Portal.txt", "Portal.7z"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Nothing_outside_of_the_game_can_be_read()
    {
        await using var server = new TestServer();
        Write(server, "Portal/daten/a.txt", "a");
        Write(server, "geheim.txt", "geheim");
        File.CreateSymbolicLink(Path.Combine(server.Games, "Portal", "link.txt"), Path.Combine(server.Games, "geheim.txt"));
        Directory.CreateSymbolicLink(Path.Combine(server.Games, "Portal", "hoch"), server.Games);
        var (member, game) = await ScanAsync(server);

        Assert.Equal("daten/a.txt", Assert.Single((await member.GetFromJsonAsync<GameFileList>($"{game}/files", Ct))!.Files).Path);
        string[] paths =
        [
            "../geheim.txt", "daten/../../geheim.txt", "daten/../daten/a.txt", "link.txt", "hoch/geheim.txt", "/etc/passwd",
            Path.Combine(server.Games, "geheim.txt"), "daten", "daten/", "daten/a.txt/", "a\0b", ".", "fehlt.txt",
        ];
        foreach (var path in paths)
            Assert.True((await member.GetAsync(FileUrl(game, path), Ct)).StatusCode == HttpStatusCode.NotFound, path);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync($"{game}/file", Ct)).StatusCode);

        foreach (var package in new[] { "..", "hoch", "daten/..", "/etc", "fehlt", "." })
        {
            Assert.True((await member.GetAsync(FileUrl(game, "geheim.txt", package), Ct)).StatusCode == HttpStatusCode.NotFound, package);
            var list = await member.GetAsync($"{game}/files?package={Uri.EscapeDataString(package)}", Ct);
            Assert.True(list.StatusCode == HttpStatusCode.NotFound, package);
        }
    }

    [Fact]
    public async Task Strangers_and_unknown_or_absent_games_get_no_files()
    {
        await using var server = new TestServer();
        Write(server, "Portal/portal.exe", "programm");
        var (member, game) = await ScanAsync(server);
        var unknown = $"/api/games/{Guid.NewGuid()}";

        var stranger = server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync($"{game}/files", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(FileUrl(game, "portal.exe"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync($"{unknown}/files", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(FileUrl(unknown, "portal.exe"), Ct)).StatusCode);

        // The drive is not connected, and nobody has scanned since.
        Directory.Delete(Path.Combine(server.Games, "Portal"), recursive: true);
        Assert.Equal(HttpStatusCode.Conflict, (await member.GetAsync($"{game}/files", Ct)).StatusCode);
    }
}
