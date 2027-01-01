using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Xunit;

namespace Archieve.Server.Tests;

public class CoverTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 1];
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 2];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string AddGame(TestServer server, string folder) =>
        Directory.CreateDirectory(Path.Combine(server.Games, folder)).FullName;

    /// <summary>Scans and waits until the background work is done.</summary>
    private static async Task<LibraryInfo> ScanAsync(HttpClient admin)
    {
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        while (true)
        {
            var library = (await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!;
            if (!library.CoversLoading)
                return library;
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task A_picture_in_the_games_folder_becomes_the_cover()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var folder = AddGame(server, "Anno 1404");
        await File.WriteAllBytesAsync(Path.Combine(folder, "Cover.JPG"), Jpeg, Ct);

        var first = Assert.Single((await ScanAsync(admin)).Games).Cover!;
        var response = await admin.GetAsync(first, Ct);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Jpeg, await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync(first, Ct)).StatusCode);

        // A new picture needs a new address, because browsers keep the old one.
        await File.WriteAllBytesAsync(Path.Combine(folder, "Cover.JPG"), Png, Ct);
        var second = Assert.Single((await ScanAsync(admin)).Games).Cover!;
        Assert.NotEqual(first, second);
        Assert.Equal("image/png", (await admin.GetAsync(second, Ct)).Content.Headers.ContentType!.MediaType);

        File.Delete(Path.Combine(folder, "Cover.JPG"));
        Assert.Null(Assert.Single((await ScanAsync(admin)).Games).Cover);
    }

    [Fact]
    public async Task A_file_that_is_no_picture_is_not_served()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        await File.WriteAllTextAsync(Path.Combine(AddGame(server, "Anno 1404"), "cover.jpg"), "<script>", Ct);

        var game = Assert.Single((await ScanAsync(admin)).Games);
        Assert.Null(game.Cover);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{game.Id}/cover", Ct)).StatusCode);
    }

    private static FakeWeb Web() => new()
    {
        ["www.steamgriddb.com/api/v2/search/autocomplete/Anno%201404"] = """
            {"success":true,"data":[
              {"id":5,"name":"Anno 1404: Venedig","types":["steam"],"verified":true},
              {"id":7,"name":"ANNO 1404","types":["gog"],"verified":true}]}
            """,
        ["www.steamgriddb.com/api/v2/grids/game/7"] =
            """{"success":true,"data":[{"id":2,"width":600,"height":900,"thumb":"https://cdn2.steamgriddb.com/thumb/a.jpg"}]}""",
        ["cdn2.steamgriddb.com/thumb/a.jpg"] = "bild",

        ["catalog.gog.com/v1/catalog"] = """
            {"pages":1,"products":[
              {"id":"1","title":"Gothic II: Gold Edition","coverVertical":"https://images.gog-statics.com/g.jpg"},
              {"id":"2","title":"Böse","coverVertical":"https://example.com/b.jpg"}]}
            """,
        ["images.gog-statics.com/g.jpg"] = "bild",

        ["store.steampowered.com/api/storesearch/"] = """
            {"total":2,"items":[{"type":"app","name":"Portal","id":400},{"type":"app","name":"Hades II","id":1145350}]}
            """,
        ["shared.akamai.steamstatic.com/store_item_assets/steam/apps/400/library_600x900.jpg"] = "bild",
        ["store.steampowered.com/api/appdetails"] =
            """{"1145350":{"success":true,"data":{"header_image":"https://shared.akamai.steamstatic.com/abc/header.jpg?t=1"}}}""",
        ["shared.akamai.steamstatic.com/abc/header.jpg"] = "bild",
    };

    [Fact]
    public async Task Each_source_steps_in_where_the_one_before_has_nothing()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        string[] found = ["Anno 1404 (GOG)", "Gothic II", "Hades II", "Portal"];
        foreach (var folder in found)
            AddGame(server, folder);
        AddGame(server, "Urlaubsfotos");
        // The catalogue names an address that does not belong to GOG.
        AddGame(server, "Böse");

        var library = await ScanAsync(admin);
        Assert.Null(library.CoverProblem);
        Assert.Equal(found, library.Games.Where(g => g.Cover is not null).Select(g => g.Title).Order());
        Assert.Equal(FakeWeb.Picture, await admin.GetByteArrayAsync(library.Games.First(g => g.Cover is not null).Cover!, Ct));
    }

    [Fact]
    public async Task Found_covers_are_not_fetched_again()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404");

        await ScanAsync(admin);
        var requests = web.Requests;
        Assert.NotEqual(0, requests);
        await ScanAsync(admin);
        Assert.Equal(requests, web.Requests);
    }

    [Theory]
    [InlineData("Empire Earth", "Empire Earth 3", null)]
    [InlineData("Empire Earth 3", "Empire Earth", null)]
    [InlineData("Empire Earth", "Empire Earth III", null)]
    [InlineData("Empire Earth", "Empire Earth Gold", "Empire Earth Gold")]
    [InlineData("Age of Wonders III", "Age of Wonders 3", "Age of Wonders 3")]
    [InlineData("Age of Wonders 3", "Age of Wonders III: Deluxe", "Age of Wonders III: Deluxe")]
    [InlineData("Final Fantasy XX", "Final Fantasy 20", "Final Fantasy 20")]
    [InlineData("Anno 1404", "Anno 1404: Venedig", "Anno 1404: Venedig")]
    // A lone "I" is a word.
    [InlineData("I Am Alive", "1 Am Alive", null)]
    public void Numbers_in_titles_must_agree(string title, string result, string? expected) =>
        Assert.Equal(expected, TitleMatch.Best(title, [result], r => r));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Schlüssel")]
    [InlineData(HttpStatusCode.TooManyRequests, "später")]
    public async Task A_failing_source_does_not_stop_the_others_and_is_asked_again_later(HttpStatusCode status, string hint)
    {
        var web = Web();
        web.Failures["www.steamgriddb.com"] = status;
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        AddGame(server, "Anno 1404");
        AddGame(server, "Portal");

        var library = await ScanAsync(admin);
        Assert.Contains(hint, library.CoverProblem);
        Assert.Equal("Portal", Assert.Single(library.Games, g => g.Cover is not null).Title);
        Assert.Null((await member.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.CoverProblem);

        web.Failures.Clear();
        library = await ScanAsync(admin);
        Assert.Null(library.CoverProblem);
        Assert.All(library.Games, g => Assert.NotNull(g.Cover));
    }
}
