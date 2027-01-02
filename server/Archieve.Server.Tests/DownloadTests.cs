using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using ZstdSharp;

namespace Archieve.Server.Tests;

public class DownloadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Write(TestServer server, string path, string text)
    {
        var file = Path.Join(server.Games, path);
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
        // Not ready, but a member who knows it, for example from having it installed, can still download it.
        var game = Assert.Single((await TestServer.AllGamesAsync(admin)).Games);
        return (member, $"/api/games/{game.Id}");
    }

    private static string FileUrl(string game, string path, string package = "") =>
        $"{game}/file?package={Uri.EscapeDataString(package)}&path={Uri.EscapeDataString(path)}";

    private static void Write(TestServer server, string path, byte[] bytes)
    {
        var file = Path.Join(server.Games, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
    }

    private static byte[] Text(int lines) =>
        Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, lines).Select(i => $"Zeile {i}: Der Kuchen ist eine Lüge.\n")));

    /// <summary>Bytes that do not get smaller, the same in every run.</summary>
    private static byte[] Noise(int length)
    {
        var bytes = new byte[length];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var zstd = new DecompressionStream(new MemoryStream(compressed));
        using var result = new MemoryStream();
        zstd.CopyTo(result);
        return result.ToArray();
    }

    /// <summary>Asks for a compressed download and returns the answer with its body as it came over the wire.</summary>
    private static async Task<(HttpResponseMessage Response, byte[] Body)> GetCompressedAsync(
        HttpClient member, string url, long? from = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}&compress=zstd" + (from is null ? "" : $"&from={from}"));
        if (ifMatch is not null)
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(ifMatch));
        var response = await member.SendAsync(request, Ct);
        return (response, await response.Content.ReadAsByteArrayAsync(Ct));
    }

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
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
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
    public async Task A_file_that_gets_smaller_is_sent_compressed_from_any_byte_on()
    {
        await using var server = new TestServer();
        var text = Text(200_000);
        Write(server, "Portal/texte.txt", text);
        var (member, game) = await ScanAsync(server);
        var url = FileUrl(game, "texte.txt");
        var version = (await member.GetAsync(url, Ct)).Headers.ETag!.Tag;

        var (response, body) = await GetCompressedAsync(member, url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("zstd", Assert.Single(response.Content.Headers.ContentEncoding));
        Assert.Equal(version, response.Headers.ETag!.Tag);
        Assert.True(body.Length < text.Length / 2, $"{body.Length} of {text.Length}");
        Assert.Equal(text, Decompress(body));

        var (rest, restBody) = await GetCompressedAsync(member, url, from: 3_000_001, ifMatch: version);
        Assert.Equal(HttpStatusCode.OK, rest.StatusCode);
        Assert.Equal("zstd", Assert.Single(rest.Content.Headers.ContentEncoding));
        Assert.Equal(text[3_000_001..], Decompress(restBody));
    }

    [Fact]
    public async Task A_file_that_does_not_get_smaller_or_is_tiny_is_sent_as_it_is()
    {
        await using var server = new TestServer();
        var noise = Noise(5 << 20);
        Write(server, "Portal/video.bin", noise);
        Write(server, "Portal/klein.txt", new string('a', 1023));
        var (member, game) = await ScanAsync(server);

        var (response, body) = await GetCompressedAsync(member, FileUrl(game, "video.bin"), from: 1_000_003);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(noise.Length - 1_000_003, response.Content.Headers.ContentLength);
        Assert.NotNull(response.Headers.ETag);
        Assert.Equal(noise[1_000_003..], body);

        var (small, smallBody) = await GetCompressedAsync(member, FileUrl(game, "klein.txt"));
        Assert.Empty(small.Content.Headers.ContentEncoding);
        Assert.Equal(1023, small.Content.Headers.ContentLength);
        Assert.Equal(new string('a', 1023), Encoding.UTF8.GetString(smallBody));

        var (end, endBody) = await GetCompressedAsync(member, FileUrl(game, "video.bin"), from: noise.Length);
        Assert.Equal((HttpStatusCode.OK, 0), (end.StatusCode, endBody.Length));
    }

    [Fact]
    public async Task A_compressed_download_does_not_mix_versions_or_start_outside_of_the_file()
    {
        await using var server = new TestServer();
        Write(server, "Portal/portal.exe", "0123456789");
        var (member, game) = await ScanAsync(server);
        var url = FileUrl(game, "portal.exe");
        var version = (await member.GetAsync(url, Ct)).Headers.ETag!.Tag;

        async Task<(HttpStatusCode, string?)> ProblemAsync(long from, string? ifMatch)
        {
            var (response, _) = await GetCompressedAsync(member, url, from, ifMatch);
            return (response.StatusCode, (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Detail);
        }

        const string outside = "Diese Stelle gibt es in der Datei nicht.";
        Assert.Equal((HttpStatusCode.BadRequest, outside), await ProblemAsync(-1, null));
        Assert.Equal((HttpStatusCode.BadRequest, outside), await ProblemAsync(11, version));

        Write(server, "Portal/portal.exe", "neue Fassung");
        Assert.Equal(
            (HttpStatusCode.PreconditionFailed, "Diese Datei hat sich geändert. Versuche es noch einmal."),
            await ProblemAsync(4, version));
        var (current, body) = await GetCompressedAsync(member, url, from: 5);
        Assert.Equal((HttpStatusCode.OK, "Fassung"), (current.StatusCode, Encoding.UTF8.GetString(body)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_becomes_shorter_while_it_is_sent_never_looks_complete(bool compressible)
    {
        await using var server = new TestServer();
        var bytes = Noise(16 << 20);
        // Half of each byte is predictable, so it is worth compressing and still too much to be sent at once.
        if (compressible)
            bytes = [.. bytes.Select(b => (byte)(b & 0x0f))];
        Write(server, "Portal/welt.pak", bytes);
        var (member, game) = await ScanAsync(server);

        var response = await member.GetAsync(
            $"{FileUrl(game, "welt.pak")}&compress=zstd", HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(compressible, response.Content.Headers.ContentEncoding.Contains("zstd"));
        // The server waits until somebody reads on, so the file is not read to its end yet.
        // The server still has the file open and shares it, as it does with a program that updates the game.
        var path = Path.Join(server.Games, "Portal", "welt.pak");
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            file.SetLength(3 << 20);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var body = await response.Content.ReadAsStreamAsync(Ct);
            await body.CopyToAsync(Stream.Null, Ct);
        });
    }

    [Fact]
    public async Task Compressing_writes_nothing_and_ranges_work_as_before_without_it()
    {
        await using var server = new TestServer();
        var text = Text(1000);
        Write(server, "Portal/texte.txt", text);
        var (member, game) = await ScanAsync(server);
        var url = FileUrl(game, "texte.txt");
        string[] Contents() =>
            [.. Directory.EnumerateFileSystemEntries(server.Games, "*", SearchOption.AllDirectories)
                .Order().Select(p => $"{p} {File.GetLastWriteTimeUtc(p).Ticks}")];
        var before = Contents();

        var (_, body) = await GetCompressedAsync(member, url);
        Assert.Equal(text, Decompress(body));
        Assert.Equal(before, Contents());

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}&from=20");
        request.Headers.Range = new RangeHeaderValue(4, 13);
        var response = await member.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(text[4..14], await response.Content.ReadAsByteArrayAsync(Ct));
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
        File.CreateSymbolicLink(Path.Join(server.Games, "Portal", "link.txt"), Path.Join(server.Games, "geheim.txt"));
        Directory.CreateSymbolicLink(Path.Join(server.Games, "Portal", "hoch"), server.Games);
        var (member, game) = await ScanAsync(server);

        Assert.Equal("daten/a.txt", Assert.Single((await member.GetFromJsonAsync<GameFileList>($"{game}/files", Ct))!.Files).Path);
        string[] paths =
        [
            "../geheim.txt", "daten/../../geheim.txt", "daten/../daten/a.txt", "link.txt", "hoch/geheim.txt", "/etc/passwd",
            Path.Join(server.Games, "geheim.txt"), "daten", "daten/", "daten/a.txt/", "a\0b", ".", "fehlt.txt",
        ];
        foreach (var path in paths)
        {
            Assert.True((await member.GetAsync(FileUrl(game, path), Ct)).StatusCode == HttpStatusCode.NotFound, path);
            var compressed = await member.GetAsync($"{FileUrl(game, path)}&compress=zstd", Ct);
            Assert.True(compressed.StatusCode == HttpStatusCode.NotFound, path);
        }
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
        Assert.Equal(
            HttpStatusCode.Unauthorized, (await stranger.GetAsync($"{FileUrl(game, "portal.exe")}&compress=zstd", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync($"{unknown}/files", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(FileUrl(unknown, "portal.exe"), Ct)).StatusCode);

        // The drive is not connected, and nobody has scanned since.
        Directory.Delete(Path.Join(server.Games, "Portal"), recursive: true);
        Assert.Equal(HttpStatusCode.Conflict, (await member.GetAsync($"{game}/files", Ct)).StatusCode);
    }
}
