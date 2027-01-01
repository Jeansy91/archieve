using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using NetVips;
using Xunit;

namespace Archieve.Server.Tests;

public class ExtraTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpClient Admin, string Url)> AddAsync(TestServer server, params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(server.Games, "Anno 1800", file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "0123456789", Ct);
        }
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        return (admin, $"/api/games/{Assert.Single((await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games).Id}");
    }

    private static async Task<List<GameExtra>> ExtrasAsync(HttpClient client, string url) =>
        (await client.GetFromJsonAsync<List<GameExtra>>($"{url}/extras", Ct))!;

    [Fact]
    public async Task Extras_are_sorted_by_kind_and_group()
    {
        await using var server = new TestServer();
        var (admin, url) = await AddAsync(
            server, "v1.0.7z", "Extras/Soundtrack/Ende.mp3", "Extras/Soundtrack/Volume I/CD 1/1.ogg", "Extras/Soundtrack/Thumbs.db",
            "Extras/MANUAL/Handbuch.PDF", "Extras/Kaffeetasse/tasse.stl", "Extras/liesmich.txt", "Extras/wallpaper/4k/01.jpg",
            "Anno 1800 - Artbook/Artbook.pdf");

        Assert.Equal(
            [
                "soundtrack|Volume I/CD 1|1.ogg|audio", "soundtrack||Ende.mp3|audio", "manual||Handbuch.PDF|pdf",
                "wallpaper|4k|01.jpg|image", "other|Kaffeetasse|tasse.stl|", "other||liesmich.txt|",
            ],
            (await ExtrasAsync(admin, url)).SelectMany(e =>
                e.Files.Select(f => $"{e.Kind}|{f.Group}|{f.Name}|{f.View}").Order(StringComparer.Ordinal)));
        // They are no versions of the game.
        Assert.Equal("v1.0", Assert.Single((await admin.GetFromJsonAsync<GameContent>($"{url}/versions", Ct))!.Versions).Version);
    }

    [Fact]
    public async Task Files_can_be_shown_in_parts_and_saved_but_nothing_else_of_the_game()
    {
        await using var server = new TestServer();
        var (admin, url) = await AddAsync(server, "anno.exe", "extras/manual/a & b.pdf", "extras/other/seite.html", "Anno - Artbook/a.pdf");

        var pdf = $"{url}/extra?path={Uri.EscapeDataString("extras/manual/a & b.pdf")}";
        var request = new HttpRequestMessage(HttpMethod.Get, pdf) { Headers = { Range = new RangeHeaderValue(2, 4) } };
        var part = await admin.SendAsync(request, Ct);
        Assert.Equal((HttpStatusCode.PartialContent, "234"), (part.StatusCode, await part.Content.ReadAsStringAsync(Ct)));
        Assert.Equal(("application/pdf", null), (part.Content.Headers.ContentType!.MediaType, part.Content.Headers.ContentDisposition));
        var saved = await admin.GetAsync(pdf + "&download=true", Ct);
        Assert.Equal("attachment", saved.Content.Headers.ContentDisposition!.DispositionType);

        // A page from a folder must never run with the user's session.
        var page = await admin.GetAsync($"{url}/extra?path=extras/other/seite.html", Ct);
        Assert.Equal(
            ("application/octet-stream", "attachment"),
            (page.Content.Headers.ContentType!.MediaType, page.Content.Headers.ContentDisposition!.DispositionType));

        foreach (var path in new[] { "", "anno.exe", "extras", "extras/../anno.exe", "Anno - Artbook/a.pdf", "extras/manual/fehlt.pdf" })
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{url}/extra?path={Uri.EscapeDataString(path)}", Ct)).StatusCode);
        foreach (var address in new[] { $"{url}/extras", $"{url}/extras/songs", $"{url}/extras/archive?kind=manual", pdf, $"{url}/extra/preview?path=x" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync(address, Ct)).StatusCode);
    }

    [Fact]
    public async Task Music_tells_its_title_length_and_cover_and_comes_as_an_album()
    {
        await using var server = new TestServer();
        var (admin, url) = await AddAsync(server, "extras/soundtrack/Vol 1/2.mp3", "extras/soundtrack/Vol 2/x.mp3", "extras/soundtrack/Vol 1/1.wav");
        var wav = Path.Combine(server.Games, "Anno 1800", "extras", "soundtrack", "Vol 1", "1.wav");
        // Three seconds of silence.
        await using (var writer = new BinaryWriter(File.Create(wav)))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + 24000);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(8000);
            writer.Write((short)1);
            writer.Write((short)8);
            writer.Write("data"u8);
            writer.Write(24000);
            writer.Write(Enumerable.Repeat((byte)128, 24000).ToArray());
        }
        using (var cover = Image.Black(600, 600, bands: 3))
        {
            var track = new ATL.Track(wav) { Title = "Aufbruch", Artist = "Orchester", Album = "Anno", TrackNumber = 1 };
            track.EmbeddedPictures.Add(ATL.PictureInfo.fromBinaryData(cover.PngsaveBuffer(), ATL.PictureInfo.PIC_TYPE.Front));
            Assert.True(track.Save());
        }

        var songs = (await admin.GetFromJsonAsync<List<Song>>($"{url}/extras/songs", Ct))!.OrderBy(s => s.Path, StringComparer.Ordinal).ToList();
        Assert.Equal(new Song("extras/soundtrack/Vol 1/1.wav", "Aufbruch", "Orchester", "Anno", null, 1, 3, true), songs[0]);
        // No music at all, but the others still show.
        Assert.Equal(new Song("extras/soundtrack/Vol 1/2.mp3", null, null, null, null, null, 0, false), songs[1]);

        using var preview = Image.NewFromBuffer(
            await admin.GetByteArrayAsync($"{url}/extra/preview?path=extras/soundtrack/Vol 1/1.wav", Ct));
        Assert.Equal(480, preview.Width);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{url}/extra/preview?path=extras/soundtrack/Vol 1/2.mp3", Ct)).StatusCode);

        var album = await admin.GetAsync($"{url}/extras/archive?kind=soundtrack&group=Vol 1", Ct);
        Assert.Equal("Vol 1.zip", album.Content.Headers.ContentDisposition!.FileName);
        using var zip = new ZipArchive(await album.Content.ReadAsStreamAsync(Ct));
        Assert.Equal(["1.wav", "2.mp3"], zip.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{url}/extras/archive?kind=manual&group=", Ct)).StatusCode);
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tif")]
    public async Task Pictures_have_smaller_previews(string extension)
    {
        await using var server = new TestServer();
        var (admin, url) = await AddAsync(server, "extras/wallpaper/kaputt.jpg");
        using (var picture = Image.Black(3000, 1000, bands: 3))
            picture.WriteToFile(Path.Combine(server.Games, "Anno 1800", "extras", "wallpaper", "gross" + extension));

        foreach (var (options, width) in new[] { ("", 480), ("", 480), ("&large=true", 2560) })
        {
            var response = await admin.GetAsync($"{url}/extra/preview?path=extras/wallpaper/gross{extension}{options}", Ct);
            Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
            using var preview = Image.NewFromBuffer(await response.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal(width, preview.Width);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{url}/extra/preview?path=extras/wallpaper/kaputt.jpg", Ct)).StatusCode);
    }
}
