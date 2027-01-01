using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>Pictures that an admin chooses one by one.</summary>
public class PictureChoiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    // Steam has "Alpha" and "Beta", GOG has "Alpha", and SteamGridDB has one picture of each kind for "Alpha".
    private static FakeWeb Web()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"}]}""",
            ["catalog.gog.com/v1/catalog"] = """
                {"products":[{"id":"7","title":"Alpha","slug":"alpha","releaseDate":"2000.01.01",
                  "coverVertical":"https://images.gog-statics.com/gogcover.jpg"}]}
                """,
            ["api.gog.com/products/7"] = """
                {"title":"Alpha","slug":"alpha","release_date":"2000-01-01","description":{"full":"Das ist der Text von GOG."},
                 "screenshots":[{"formatted_images":[
                   {"formatter_name":"ggvgm_2x","image_url":"//images.gog-statics.com/gogsmall.jpg"},
                   {"formatter_name":"ggvgl_2x","image_url":"https://images.gog-statics.com/goglarge.jpg"}]}]}
                """,
        };
        foreach (var name in new[] { "gogcover", "gogsmall", "goglarge" })
            web[$"images.gog-statics.com/{name}.jpg"] = $"bild:{name}";
        AddSteam(web, 1, "Alpha", 2000);
        AddSteam(web, 2, "Beta", 1995);
        foreach (var (list, id, name) in new[] { ("grids", 11, "gridcover"), ("heroes", 12, "gridbanner"), ("logos", 13, "gridlogo") })
        {
            web[$"www.steamgriddb.com/api/v2/{list}/steam/1"] = $$$"""
                {"data":[{"id":{{{id}}},"thumb":"https://cdn2.steamgriddb.com/{{{name}}}-thumb.jpg",
                  "url":"https://cdn2.steamgriddb.com/{{{name}}}.jpg"}]}
                """;
            web[$"cdn2.steamgriddb.com/{name}.jpg"] = $"bild:{name}";
            web[$"cdn2.steamgriddb.com/{name}-thumb.jpg"] = $"bild:{name}-thumb";
        }
        return web;
    }

    private static void AddSteam(FakeWeb web, int id, string name, int year)
    {
        const string host = "shared.akamai.steamstatic.com";
        foreach (var language in new[] { "german", "english" })
        {
            web[$"store.steampowered.com/api/appdetails?appids={id}&l={language}"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [$"{id}"] = new
                {
                    data = new
                    {
                        name, short_description = $"Text {id} {language}.", release_date = new { date = $"1. Okt. {year}" },
                        header_image = $"https://{host}/header{id}.jpg",
                        screenshots = Enumerable.Range(1, 2).Select(n => new
                        {
                            path_thumbnail = $"https://{host}/small{id}-{n}.jpg", path_full = $"https://{host}/shot{id}-{n}.jpg",
                        }),
                    },
                },
            });
        }
        foreach (var picture in new[] { $"header{id}", $"shot{id}-1", $"shot{id}-2", $"small{id}-1", $"small{id}-2" })
            web[$"{host}/{picture}.jpg"] = $"bild:{picture}";
        foreach (var (file, kind) in new[] { ("library_600x900.jpg", "cover"), ("library_hero.jpg", "banner"), ("logo.png", "logo") })
            web[$"{host}/store_item_assets/steam/apps/{id}/{file}"] = $"bild:{kind}{id}";
    }

    private static async Task<(HttpClient Admin, Guid Id)> LoadedAsync(TestServer server)
    {
        var (admin, id) = await AddGameAsync(server, "Alpha (2000)");
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);
        return (admin, id);
    }

    // With the entries of Steam and GOG.
    private static async Task<(HttpClient Admin, Guid Id)> BothShopsAsync(TestServer server)
    {
        var (admin, id) = await LoadedAsync(server);
        await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["steam:1", "gog:7"]));
        return (admin, id);
    }

    private static async Task<GamePage> MatchAsync(HttpClient admin, Guid id, MatchChange change)
    {
        var response = await admin.PutAsJsonAsync($"/api/games/{id}/match", change, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
    }

    private static async Task<PictureChoices> OffersAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<PictureChoices>($"/api/games/{id}/pictures/offers", Ct))!;

    private static KindChoice Of(PictureChoices choices, string kind) => choices.Kinds.Single(k => k.Kind == kind);

    // The id of the offer whose preview shows this picture.
    private static async Task<string> IdAsync(HttpClient admin, PictureChoices choices, string kind, string preview)
    {
        foreach (var offer in Of(choices, kind).Offers)
        {
            if ((await admin.GetByteArrayAsync(offer.Preview, Ct)).SequenceEqual(PictureOf(preview)))
                return offer.Id;
        }
        throw new InvalidOperationException($"No offer of {kind} shows {preview}.");
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient admin, Guid id, PictureChange change) =>
        admin.PutAsJsonAsync($"/api/games/{id}/pictures", change, Ct);

    private static async Task<GamePage> PickAsync(HttpClient admin, Guid id, PictureChange change)
    {
        var response = await PutAsync(admin, id, change);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
    }

    private static async Task<string> ProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString()!;

    // One of each kind and two screenshots, none of them what Archieve takes by itself.
    private static async Task<PictureChange> ChosenAsync(HttpClient admin, Guid id)
    {
        var offers = await OffersAsync(admin, id);
        return new PictureChange(
            Cover: [await IdAsync(admin, offers, "cover", "header1")],
            Banner: [await IdAsync(admin, offers, "banner", "small1-2")],
            Logo: [await IdAsync(admin, offers, "logo", "gridlogo-thumb")],
            Screenshots: [await IdAsync(admin, offers, "screenshots", "gogsmall"), await IdAsync(admin, offers, "screenshots", "small1-2")]);
    }

    private static string FolderOf(TestServer server) => Path.Join(server.Games, "Alpha (2000)");

    private static async Task<byte[]> FileAsync(TestServer server, string name) =>
        await File.ReadAllBytesAsync(Path.Join(FolderOf(server), name), Ct);

    private static string[] Shots(TestServer server) =>
        [.. Directory.GetFiles(Path.Join(FolderOf(server), "Screenshots")).Select(f => Path.GetFileName(f)).Order()];

    private static string NfoOf(TestServer server) => Path.Join(FolderOf(server), "game.nfo");

    private static List<XElement> Picked(TestServer server) => [.. XDocument.Load(NfoOf(server)).Root!.Elements("picked")];

    private static async Task AssertChosenAsync(TestServer server)
    {
        Assert.Equal(PictureOf("header1"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("shot1-2"), await FileAsync(server, "banner.jpg"));
        Assert.Equal(PictureOf("gridlogo"), await FileAsync(server, "logo.jpg"));
        Assert.Equal(["01.jpg", "02.jpg"], Shots(server));
        Assert.Equal(PictureOf("goglarge"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
        Assert.Equal(PictureOf("shot1-2"), await FileAsync(server, Path.Join("Screenshots", "02.jpg")));
    }

    [Fact]
    public async Task All_entries_and_SteamGridDB_offer_their_pictures()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var page = await PageAsync(admin, id);

        var choices = await OffersAsync(admin, id);
        Assert.Null(choices.Problem);
        Assert.Equal(["cover", "banner", "logo", "screenshots"], choices.Kinds.Select(k => k.Kind));
        Assert.All(choices.Kinds, k => Assert.Equal(("free", false), (k.State, k.IsPicked)));
        Assert.Equal(["Steam", "Steam", "GOG", "SteamGridDB"], Of(choices, "cover").Offers.Select(o => o.Shop));
        // The screenshots follow the real banners.
        Assert.Equal(["Steam", "SteamGridDB", "Steam", "Steam", "GOG"], Of(choices, "banner").Offers.Select(o => o.Shop));
        Assert.Equal(["Steam", "SteamGridDB"], Of(choices, "logo").Offers.Select(o => o.Shop));
        Assert.Equal(["Steam", "Steam", "GOG"], Of(choices, "screenshots").Offers.Select(o => o.Shop));
        Assert.All(choices.Kinds.SelectMany(k => k.Offers), o =>
        {
            Assert.Equal(("Alpha", (int?)null), (o.Title, o.Picked));
            Assert.Matches("^(steam|gog|steamgriddb)-[0-9]+-[0-9a-f]{12}$", o.Id);
        });
        Assert.Equal([page.Cover!], Of(choices, "cover").Current);
        Assert.Equal(page.Pictures, [.. Of(choices, "banner").Current, .. Of(choices, "screenshots").Current]);
        Assert.Equal([page.Logo!], Of(choices, "logo").Current);

        var preview = await admin.GetAsync(Of(choices, "screenshots").Offers[^1].Preview, Ct);
        Assert.Equal(PictureOf("gogsmall"), await preview.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal((true, TimeSpan.FromDays(1)), (preview.Headers.CacheControl!.Private, preview.Headers.CacheControl.MaxAge));
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/games/{id}/pictures/offers/steam-1-000000000000", Ct)).StatusCode);
    }

    [Fact]
    public async Task Chosen_pictures_are_written_in_their_order_without_leftovers()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var before = await PageAsync(admin, id);
        var chosen = await ChosenAsync(admin, id);

        var page = await PickAsync(admin, id, chosen);
        await AssertChosenAsync(server);
        Assert.NotEqual(before.Cover, page.Cover);
        Assert.Equal(PictureOf("goglarge"), await admin.GetByteArrayAsync(page.Pictures[1], Ct));
        var choices = await OffersAsync(admin, id);
        Assert.All(choices.Kinds, k => Assert.Equal(("free", true), (k.State, k.IsPicked)));
        Assert.Equal(chosen.Screenshots!.Order(), Of(choices, "screenshots").Offers.Where(o => o.Picked is not null).Select(o => o.Id).Order());
        Assert.Equal(["cover", "banner", "logo", "screenshots", "screenshots"], Picked(server).Select(e => (string?)e.Attribute("kind")));
        Assert.Equal(chosen.Screenshots, Picked(server).Skip(3).Select(e => e.Value));

        // Swapped, then one alone.
        await PickAsync(admin, id, new PictureChange(Screenshots: [chosen.Screenshots![1], chosen.Screenshots[0]]));
        Assert.Equal(PictureOf("shot1-2"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
        page = await PickAsync(admin, id, new PictureChange(Screenshots: [chosen.Screenshots[0]]));
        Assert.Equal(["01.jpg"], Shots(server));
        Assert.Equal(2, page.Pictures.Count);
        Assert.Equal(PictureOf("header1"), await FileAsync(server, "cover.jpg"));
    }

    [Fact]
    public async Task A_folder_that_takes_no_pictures_keeps_the_choice_in_the_data_folder()
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(FolderOf(server)).FullName;
        // A file where the folder for the screenshots would have to be.
        await File.WriteAllTextAsync(Path.Join(folder, "Screenshots"), "x", Ct);
        var (admin, id) = await LoadedAsync(server);
        var offers = await OffersAsync(admin, id);
        var shot = await IdAsync(admin, offers, "screenshots", "small1-2");

        var page = await PickAsync(admin, id, new PictureChange(Screenshots: [shot]));
        Assert.Equal(PictureOf("shot1-2"), await admin.GetByteArrayAsync(page.Pictures[^1], Ct));

        await ScanAsync(admin);
        page = await LoadAsync(admin, id);
        Assert.Equal(PictureOf("shot1-2"), await admin.GetByteArrayAsync(page.Pictures[^1], Ct));
        Assert.True(Of(await OffersAsync(admin, id), "screenshots").IsPicked);
    }

    [Fact]
    public async Task Offers_tell_the_place_of_each_chosen_picture()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var offered = Of(await OffersAsync(admin, id), "screenshots").Offers.Select(o => o.Id).ToList();

        await PickAsync(admin, id, new PictureChange(Screenshots: [offered[1], offered[0]]));
        Assert.Equal([2, 1, null], Of(await OffersAsync(admin, id), "screenshots").Offers.Select(o => o.Picked));
    }

    [Fact]
    public async Task An_empty_list_lets_Archieve_choose_again()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        string[] files = ["cover.jpg", "banner.jpg", "logo.jpg", Path.Join("Screenshots", "01.jpg")];
        var automatic = new List<byte[]>();
        foreach (var file in files)
            automatic.Add(await FileAsync(server, file));
        await PickAsync(admin, id, await ChosenAsync(admin, id));

        await PickAsync(admin, id, new PictureChange(Cover: [], Banner: [], Logo: [], Screenshots: []));
        for (var i = 0; i < files.Length; i++)
            Assert.Equal(automatic[i], await FileAsync(server, files[i]));
        Assert.Empty(Picked(server));
        Assert.All((await OffersAsync(admin, id)).Kinds, k => Assert.False(k.IsPicked));
    }

    [Fact]
    public async Task Chosen_pictures_survive_scans_other_picture_entries_and_a_new_database()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var chosen = await ChosenAsync(admin, id);
        await PickAsync(admin, id, chosen);

        await ScanAsync(admin);
        await LoadAsync(admin, id);
        await AssertChosenAsync(server);
        await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["steam:1"], Pictures: ["steam:2"], ReplacePictures: true));
        await AssertChosenAsync(server);
        await MatchAsync(admin, id, new MatchChange("steam:1", "entry"));
        await AssertChosenAsync(server);

        // By hand: other entries for the pictures, and a further one for the texts.
        var document = XDocument.Load(NfoOf(server));
        document.Root!.Element("picturesource")!.Value = "gog:7";
        document.Root.Element("source")!.AddAfterSelf(new XElement("source", "gog:7"));
        document.Save(NfoOf(server));
        await ScanAsync(admin);
        await LoadAsync(admin, id);
        await AssertChosenAsync(server);
        Assert.Equal(5, Picked(server).Count);

        var web = Web();
        await using var second = new TestServer(web: web);
        Directory.Move(FolderOf(server), FolderOf(second));
        var (admin2, _) = await AddGameAsync(second, "Alpha (2000)");
        await Fetcher(second).FetchNextAsync(Ct);
        await TestServer.WaitForBackgroundAsync(admin2);
        await AssertChosenAsync(second);
        Assert.DoesNotContain(web.Log, r => r.Address.AbsolutePath.EndsWith(".jpg", StringComparison.Ordinal)
            || r.Address.AbsolutePath.EndsWith(".png", StringComparison.Ordinal));
        // The server knows no offers yet, so it lists them again.
        await PickAsync(admin2, id, new PictureChange(Cover: chosen.Cover));
        await AssertChosenAsync(second);
    }

    [Theory]
    [InlineData("entry", "steam:2")]
    [InlineData("auto", null)]
    [InlineData("none", null)]
    public async Task Another_game_ends_the_choice(string mode, string? source)
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        await PickAsync(admin, id, await ChosenAsync(admin, id));

        await MatchAsync(admin, id, new MatchChange(source, mode));
        Assert.Empty(Picked(server));
        Assert.All((await OffersAsync(admin, id)).Kinds, k => Assert.False(k.IsPicked));
        var cover = Path.Join(FolderOf(server), "cover.jpg");
        Assert.False(File.Exists(cover) && (await File.ReadAllBytesAsync(cover, Ct)).SequenceEqual(PictureOf("header1")));
    }

    [Fact]
    public async Task Another_entry_by_hand_ends_the_choice()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var offers = await OffersAsync(admin, id);
        await PickAsync(admin, id, new PictureChange(Cover: [await IdAsync(admin, offers, "cover", "header1")]));

        var document = XDocument.Load(NfoOf(server));
        document.Root!.Element("source")!.Value = "steam:2";
        document.Save(NfoOf(server));
        await ScanAsync(admin);
        await LoadAsync(admin, id);
        Assert.Empty(Picked(server));
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
    }

    [Fact]
    public async Task A_deleted_picture_ends_the_choice_of_its_kind()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var automatic = await FileAsync(server, "cover.jpg");
        await PickAsync(admin, id, await ChosenAsync(admin, id));

        File.Delete(Path.Join(FolderOf(server), "cover.jpg"));
        Directory.Delete(Path.Join(FolderOf(server), "Screenshots"), recursive: true);
        await ScanAsync(admin);
        await Fetcher(server).FetchNextAsync(Ct);
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);

        Assert.Equal(["banner", "logo"], Picked(server).Select(e => (string?)e.Attribute("kind")));
        Assert.Equal(automatic, await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("shot1-1"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
    }

    [Fact]
    public async Task An_own_picture_is_never_replaced()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await File.WriteAllBytesAsync(Path.Join(FolderOf(server), "cover.jpg"), PictureOf("mine"), Ct);
        var offers = await OffersAsync(admin, id);
        Assert.Equal("own", Of(offers, "cover").State);
        var cover = await IdAsync(admin, offers, "cover", "header1");
        var logo = await IdAsync(admin, offers, "logo", "gridlogo-thumb");
        var before = await FileAsync(server, "logo.jpg");

        var response = await PutAsync(admin, id, new PictureChange(Cover: [cover], Logo: [logo], Replace: ["cover"]));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Im Ordner liegt ein eigenes Cover. Archieve ersetzt es nicht, lösche es dort zuerst.", await ProblemAsync(response));
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(before, await FileAsync(server, "logo.jpg"));
        Assert.Empty(Picked(server));
    }

    [Fact]
    public async Task A_picture_of_unknown_origin_needs_consent()
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(FolderOf(server)).FullName;
        await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("mine"), Ct);
        var (admin, id) = await LoadedAsync(server);
        var offers = await OffersAsync(admin, id);
        Assert.Equal("unknown", Of(offers, "logo").State);
        var logo = await IdAsync(admin, offers, "logo", "gridlogo-thumb");

        var response = await PutAsync(admin, id, new PictureChange(Logo: [logo], Replace: ["cover"]));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Logo", await ProblemAsync(response));
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "logo.jpg"));

        await PickAsync(admin, id, new PictureChange(Logo: [logo], Replace: ["logo"]));
        Assert.Equal(PictureOf("gridlogo"), await FileAsync(server, "logo.jpg"));
    }

    [Fact]
    public async Task Choices_that_make_no_sense_are_refused()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var offers = await OffersAsync(admin, id);
        var cover = await IdAsync(admin, offers, "cover", "header1");
        var shot = await IdAsync(admin, offers, "screenshots", "small1-1");
        // Shown by a preview, but no entry of the game.
        var other = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/steam:2", Ct))!.Pictures[0].Id;

        foreach (var change in new PictureChange[]
        {
            new(Cover: ["steam-1-000000000000"]), new(Cover: ["../../etc"]), new(Cover: [other]), new(Cover: [shot]),
            new(Logo: [cover]), new(Cover: [cover, shot]), new(Screenshots: [shot, shot]),
            new(Screenshots: [.. Enumerable.Range(0, 13).Select(n => $"steam-1-{n:000000000000}")]),
            new(Cover: [null!]), new(Cover: [cover], Replace: ["anything"]),
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, id, change)).StatusCode);
        Assert.Empty(Picked(server));
    }

    [Fact]
    public async Task A_picture_that_cannot_be_loaded_changes_nothing()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await BothShopsAsync(server);
        var chosen = await ChosenAsync(admin, id);
        var cover = await FileAsync(server, "cover.jpg");
        var before = await PageAsync(admin, id);

        web.Failures["images.gog-statics.com"] = HttpStatusCode.ServiceUnavailable;
        var response = await PutAsync(admin, id, chosen);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("GOG", await ProblemAsync(response));
        Assert.Equal(cover, await FileAsync(server, "cover.jpg"));
        Assert.Equal(before.Cover, (await PageAsync(admin, id)).Cover);
        Assert.Empty(Picked(server));
    }

    [Fact]
    public async Task Only_admins_choose_pictures()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");

        foreach (var address in new[] { "pictures/offers", "pictures/offers/steam-1-000000000000", "match/preview/steam:2" })
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/games/{id}/{address}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(member, id, new PictureChange())).StatusCode);
    }

    [Fact]
    public async Task The_preview_of_an_entry_shows_its_texts_and_pictures_and_stores_nothing()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var nfo = await File.ReadAllBytesAsync(NfoOf(server), Ct);
        var before = await PageAsync(admin, id);

        var preview = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/steam:2", Ct))!;
        Assert.Equal(("Text 2 german.", "Text 2 english.", null), (preview.De, preview.En, preview.Problem));
        Assert.Equal(["cover", "cover", "banner", "logo", "screenshots", "screenshots"], preview.Pictures.Select(p => p.Kind));
        Assert.Equal(PictureOf("small2-1"), await admin.GetByteArrayAsync(preview.Pictures[4].Preview, Ct));
        var gog = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/gog:7", Ct))!;
        Assert.Equal("Das ist der Text von GOG.", gog.De);
        Assert.Equal(["cover", "screenshots"], gog.Pictures.Select(p => p.Kind));

        Assert.Equal(nfo, await File.ReadAllBytesAsync(NfoOf(server), Ct));
        var after = await PageAsync(admin, id);
        Assert.Equal((before.Description, before.Cover, before.Match.Source), (after.Description, after.Cover, after.Match.Source));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{id}/match/preview/steam:99", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/games/{id}/match/preview/steam:x", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_preview_of_a_Wikipedia_entry_shows_its_articles()
    {
        await using var server = new TestServer(web: DescriptionTests.Web());
        var (admin, id) = await AddGameAsync(server);

        var preview = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/wikidata:Q1", Ct))!;
        Assert.Equal(("Portal ist ein Computerspiel von Valve.", "Portal is a video game by Valve."), (preview.De, preview.En));
        Assert.Empty(preview.Pictures);
    }
}
