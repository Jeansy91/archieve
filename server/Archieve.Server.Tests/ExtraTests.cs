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
        foreach (var address in new[] { $"{url}/extras", pdf, $"{url}/extra/preview?path=x" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync(address, Ct)).StatusCode);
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
