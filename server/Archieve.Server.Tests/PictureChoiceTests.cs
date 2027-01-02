using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using NetVips;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>Pictures that an admin chooses one by one.</summary>
public class PictureChoiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    // Steam has "Alpha" and "Beta", GOG has "Alpha", and SteamGridDB has one picture of each kind for "Alpha",
    // and a second logo, which Archieve does not take by itself.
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
        web["www.steamgriddb.com/api/v2/logos/steam/1"] = """
            {"data":[{"id":13,"thumb":"https://cdn2.steamgriddb.com/gridlogo-thumb.jpg","url":"https://cdn2.steamgriddb.com/gridlogo.jpg"},
              {"id":14,"thumb":"https://cdn2.steamgriddb.com/picklogo-thumb.jpg","url":"https://cdn2.steamgriddb.com/picklogo.jpg"}]}
            """;
        web["cdn2.steamgriddb.com/picklogo.jpg"] = "bild:picklogo";
        web["cdn2.steamgriddb.com/picklogo-thumb.jpg"] = "bild:picklogo-thumb";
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

    // What the page offers: the pictures of all entries of the game, each once.
    private static async Task<List<PreviewPicture>> OffersAsync(HttpClient admin, Guid id)
    {
        var details = await DetailsAsync(admin, id);
        var offers = new List<PreviewPicture>();
        foreach (var source in details.Texts.Concat(details.Pictures).Select(c => c.Source).Distinct())
            offers.AddRange((await PreviewAsync(admin, id, source)).Pictures);
        return [.. offers.DistinctBy(o => o.Id)];
    }

    private static async Task<MatchDetails> DetailsAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;

    private static async Task<EntryPreview> PreviewAsync(HttpClient admin, Guid id, string source) =>
        (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/{source}", Ct))!;

    private static async Task<PictureKind> KindAsync(HttpClient admin, Guid id, string kind) =>
        (await DetailsAsync(admin, id)).PictureKinds.Single(k => k.Kind == kind);

    private static List<PreviewPicture> Of(List<PreviewPicture> offers, string kind) => [.. offers.Where(o => o.Kind == kind)];

    // The id of the offer whose preview shows this picture.
    private static async Task<string> IdAsync(HttpClient admin, List<PreviewPicture> offers, string kind, string preview)
    {
        foreach (var offer in Of(offers, kind))
        {
            if ((await admin.GetByteArrayAsync(offer.Preview, Ct)).SequenceEqual(PictureOf(preview)))
                return offer.Id;
        }
        throw new InvalidOperationException($"No offer of {kind} shows {preview}.");
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient admin, Guid id, MatchChange change) =>
        admin.PutAsJsonAsync($"/api/games/{id}/match", change, Ct);

    private static Task<HttpResponseMessage> PutAsync(
        HttpClient admin, Guid id, PicturePicks picks, List<string>? replace = null) =>
        PutAsync(admin, id, new MatchChange(null, "pictures", Picks: picks, Replace: replace));

    private static async Task<GamePage> PickAsync(
        HttpClient admin, Guid id, PicturePicks picks, List<string>? replace = null) =>
        await MatchAsync(admin, id, new MatchChange(null, "pictures", Picks: picks, Replace: replace));

    private static async Task<string> ProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString()!;

    // One of each kind and two screenshots, none of them what Archieve takes by itself.
    private static async Task<PicturePicks> ChosenAsync(HttpClient admin, Guid id)
    {
        var offers = await OffersAsync(admin, id);
        return new PicturePicks(
            Cover: [await IdAsync(admin, offers, "cover", "header1")],
            Banner: [await IdAsync(admin, offers, "banner", "small1-2")],
            Logo: [await IdAsync(admin, offers, "logo", "picklogo-thumb")],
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
        Assert.Equal(PictureOf("picklogo"), await FileAsync(server, "logo.jpg"));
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

        var details = await DetailsAsync(admin, id);
        Assert.Null(details.Problem);
        Assert.False(details.OwnText);
        Assert.Equal(["cover", "banner", "logo", "screenshots"], details.PictureKinds.Select(k => k.Kind));
        Assert.All(details.PictureKinds, k => Assert.Equal(("free", 0), (k.State, k.Picked.Count)));
        var offers = await OffersAsync(admin, id);
        Assert.Equal(["Steam", "Steam", "SteamGridDB", "GOG"], Of(offers, "cover").Select(o => o.Shop));
        // The screenshots follow the real banners.
        Assert.Equal(["Steam", "SteamGridDB", "Steam", "Steam", "GOG"], Of(offers, "banner").Select(o => o.Shop));
        Assert.Equal(["Steam", "SteamGridDB", "SteamGridDB"], Of(offers, "logo").Select(o => o.Shop));
        Assert.Equal(["Steam", "Steam", "GOG"], Of(offers, "screenshots").Select(o => o.Shop));
        Assert.All(offers, o =>
        {
            Assert.Equal("Alpha", o.Title);
            Assert.Matches("^(steam|gog|steamgriddb)-[0-9]+-[0-9a-f]{12}$", o.Id);
        });
        var current = details.PictureKinds.ToDictionary(k => k.Kind, k => k.Current);
        Assert.Equal([page.Cover!], current["cover"]);
        Assert.Equal(page.Pictures, [.. current["banner"], .. current["screenshots"]]);
        Assert.Equal([page.Logo!], current["logo"]);

        var preview = await admin.GetAsync(Of(offers, "screenshots")[^1].Preview, Ct);
        Assert.Equal(PictureOf("gogsmall"), await preview.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal((true, TimeSpan.FromDays(1)), (preview.Headers.CacheControl!.Private, preview.Headers.CacheControl.MaxAge));
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/games/{id}/pictures/offers/steam-1-000000000000", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_same_picture_has_the_same_id_for_every_entry()
    {
        var web = Web();
        web["www.steamgriddb.com/api/v2/search/autocomplete/Alpha"] = """{"data":[{"id":5,"name":"Alpha"}]}""";
        web["www.steamgriddb.com/api/v2/grids/game/5"] = """
            {"data":[{"id":11,"thumb":"https://cdn2.steamgriddb.com/gridcover-thumb.jpg",
              "url":"https://cdn2.steamgriddb.com/gridcover.jpg"}]}
            """;
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);

        var steam = (await PreviewAsync(admin, id, "steam:1")).Pictures.Single(p => p is { Shop: "SteamGridDB", Kind: "cover" });
        var gog = (await PreviewAsync(admin, id, "gog:7")).Pictures.Single(p => p is { Shop: "SteamGridDB", Kind: "cover" });
        Assert.Equal(steam.Id, gog.Id);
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
        var details = await DetailsAsync(admin, id);
        Assert.All(details.PictureKinds, k => Assert.Equal(("free", true), (k.State, k.Picked.Count > 0)));
        Assert.Equal(chosen.Screenshots!, details.PictureKinds[^1].Picked);
        Assert.Equal(["cover", "banner", "logo", "screenshots", "screenshots"], Picked(server).Select(e => (string?)e.Attribute("kind")));
        Assert.Equal(chosen.Screenshots, Picked(server).Skip(3).Select(e => e.Value));

        // Swapped, then one alone.
        await PickAsync(admin, id, new PicturePicks(Screenshots: [chosen.Screenshots![1], chosen.Screenshots[0]]));
        Assert.Equal(PictureOf("shot1-2"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
        page = await PickAsync(admin, id, new PicturePicks(Screenshots: [chosen.Screenshots[0]]));
        Assert.Equal(["01.jpg"], Shots(server));
        Assert.Equal(2, page.Pictures.Count);
        Assert.Equal(PictureOf("header1"), await FileAsync(server, "cover.jpg"));
    }

    [Fact]
    public async Task A_large_picture_chosen_by_hand_is_made_smaller()
    {
        var web = Web();
        byte[] large;
        using (var noise = Image.Gaussnoise(8000, 2000, sigma: 60, mean: 128))
        using (var grey = noise.Cast(Enums.BandFormat.Uchar))
            large = grey.PngsaveBuffer(compression: 1);
        web.Files["cdn2.steamgriddb.com/picklogo.jpg"] = () => new ByteArrayContent(large);
        await using var server = new TestServer(web: web);
        var (admin, id) = await BothShopsAsync(server);
        var logo = await IdAsync(admin, await OffersAsync(admin, id), "logo", "picklogo-thumb");

        await PickAsync(admin, id, new PicturePicks(Logo: [logo]));

        using var stored = Image.NewFromBuffer(await FileAsync(server, "logo.webp"));
        Assert.Equal((3840, 960), (stored.Width, stored.Height));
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

        var page = await PickAsync(admin, id, new PicturePicks(Screenshots: [shot]));
        Assert.Equal(PictureOf("shot1-2"), await admin.GetByteArrayAsync(page.Pictures[^1], Ct));

        await ScanAsync(admin);
        page = await LoadAsync(admin, id);
        Assert.Equal(PictureOf("shot1-2"), await admin.GetByteArrayAsync(page.Pictures[^1], Ct));
        Assert.Equal([shot], (await KindAsync(admin, id, "screenshots")).Picked);
    }

    [Fact]
    public async Task The_chosen_pictures_are_listed_in_their_order()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var offered = Of(await OffersAsync(admin, id), "screenshots").Select(o => o.Id).ToList();

        await PickAsync(admin, id, new PicturePicks(Screenshots: [offered[1], offered[0]]));
        Assert.Equal([offered[1], offered[0]], (await KindAsync(admin, id, "screenshots")).Picked);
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

        await PickAsync(admin, id, new PicturePicks(Cover: [], Banner: [], Logo: [], Screenshots: []));
        for (var i = 0; i < files.Length; i++)
            Assert.Equal(automatic[i], await FileAsync(server, files[i]));
        Assert.Empty(Picked(server));
        Assert.All((await DetailsAsync(admin, id)).PictureKinds, k => Assert.Empty(k.Picked));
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
        await MatchAsync(admin, id,
            new MatchChange(null, "entries", Texts: ["steam:1", "gog:7"], Pictures: ["steam:2"], ReplacePictures: true));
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
        await PickAsync(admin2, id, new PicturePicks(Cover: chosen.Cover));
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
        Assert.All((await DetailsAsync(admin, id)).PictureKinds, k => Assert.Empty(k.Picked));
        var cover = Path.Join(FolderOf(server), "cover.jpg");
        Assert.False(File.Exists(cover) && (await File.ReadAllBytesAsync(cover, Ct)).SequenceEqual(PictureOf("header1")));
    }

    [Fact]
    public async Task Another_entry_by_hand_ends_the_choice()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var offers = await OffersAsync(admin, id);
        await PickAsync(admin, id, new PicturePicks(Cover: [await IdAsync(admin, offers, "cover", "header1")]));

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
        Assert.Equal("own", (await KindAsync(admin, id, "cover")).State);
        var cover = await IdAsync(admin, offers, "cover", "header1");
        var logo = await IdAsync(admin, offers, "logo", "picklogo-thumb");
        var before = await FileAsync(server, "logo.jpg");

        var response = await PutAsync(admin, id, new PicturePicks(Cover: [cover], Logo: [logo]), ["cover"]);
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
        Assert.Equal("unknown", (await KindAsync(admin, id, "logo")).State);
        var logo = await IdAsync(admin, offers, "logo", "picklogo-thumb");

        var response = await PutAsync(admin, id, new PicturePicks(Logo: [logo]), ["cover"]);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Logo", await ProblemAsync(response));
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "logo.jpg"));

        await PickAsync(admin, id, new PicturePicks(Logo: [logo]), ["logo"]);
        Assert.Equal(PictureOf("picklogo"), await FileAsync(server, "logo.jpg"));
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
        var other = (await PreviewAsync(admin, id, "steam:2")).Pictures[0].Id;

        foreach (var picks in new PicturePicks[]
        {
            new(Cover: ["steam-1-000000000000"]), new(Cover: ["../../etc"]), new(Cover: [other]), new(Cover: [shot]),
            new(Logo: [cover]), new(Cover: [cover, shot]), new(Screenshots: [shot, shot]),
            new(Screenshots: [.. Enumerable.Range(0, 13).Select(n => $"steam-1-{n:000000000000}")]),
            new(Cover: [null!]),
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, id, picks)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PutAsync(admin, id, new PicturePicks(Cover: [cover]), ["anything"])).StatusCode);
        foreach (var mode in new[] { "entry", "none", "auto" })
        {
            var change = new MatchChange("steam:1", mode, Picks: new PicturePicks(Cover: [cover]));
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, id, change)).StatusCode);
        }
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

        foreach (var address in new[] { "match", "pictures/offers/steam-1-000000000000", "match/preview/steam:2" })
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/games/{id}/{address}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(member, id, new PicturePicks())).StatusCode);
        var change = new MatchChange(null, "entries", Texts: ["steam:2"], Picks: new PicturePicks());
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(member, id, change)).StatusCode);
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
        Assert.Equal(["cover", "cover", "banner", "logo", "screenshots", "screenshots", "banner", "banner"],
            preview.Pictures.Select(p => p.Kind));
        Assert.All(preview.Pictures, p => Assert.Equal(("Steam", "Beta"), (p.Shop, p.Title)));
        Assert.Equal(PictureOf("small2-1"), await admin.GetByteArrayAsync(preview.Pictures[4].Preview, Ct));
        var gog = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/gog:7", Ct))!;
        Assert.Equal("Das ist der Text von GOG.", gog.De);
        Assert.Equal(["cover", "screenshots", "banner"], gog.Pictures.Select(p => p.Kind));

        Assert.Equal(nfo, await File.ReadAllBytesAsync(NfoOf(server), Ct));
        var after = await PageAsync(admin, id);
        Assert.Equal((before.Description, before.Cover, before.Match.Source), (after.Description, after.Cover, after.Match.Source));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{id}/match/preview/steam:99", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/games/{id}/match/preview/steam:x", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_Wikidata_entry_has_no_preview()
    {
        await using var server = new TestServer(web: DescriptionTests.Web());
        var (admin, id) = await AddGameAsync(server);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.GetAsync($"/api/games/{id}/match/preview/wikidata:Q1", Ct)).StatusCode);
    }

    // The offers of entries that need not belong to the game yet.
    private static async Task<List<PreviewPicture>> PreviewsAsync(HttpClient admin, Guid id, params string[] sources)
    {
        var offers = new List<PreviewPicture>();
        foreach (var source in sources)
            offers.AddRange((await PreviewAsync(admin, id, source)).Pictures);
        return [.. offers.DistinctBy(o => o.Id)];
    }

    [Fact]
    public async Task Entries_and_mixed_pictures_of_a_new_entry_are_saved_at_once()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        var offers = await PreviewsAsync(admin, id, "steam:1", "gog:7");
        var picks = new PicturePicks(
            Cover: [await IdAsync(admin, offers, "cover", "gogcover")],
            Screenshots:
            [
                await IdAsync(admin, offers, "screenshots", "small1-2"), await IdAsync(admin, offers, "screenshots", "gogsmall"),
                await IdAsync(admin, offers, "screenshots", "small1-1"),
            ]);

        var page = await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["steam:1", "gog:7"], Picks: picks));
        Assert.Equal(["steam:1", "gog:7"], page.Match.Texts.Select(l => l.Source));
        Assert.Equal(PictureOf("gogcover"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(["01.jpg", "02.jpg", "03.jpg"], Shots(server));
        Assert.Equal(PictureOf("shot1-2"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
        Assert.Equal(PictureOf("goglarge"), await FileAsync(server, Path.Join("Screenshots", "02.jpg")));
        Assert.Equal(PictureOf("shot1-1"), await FileAsync(server, Path.Join("Screenshots", "03.jpg")));
        // The kinds without a choice are automatic.
        Assert.Equal(PictureOf("gridlogo"), await FileAsync(server, "logo.jpg"));
        Assert.Equal(picks.Screenshots!, (await KindAsync(admin, id, "screenshots")).Picked);
    }

    [Fact]
    public async Task A_picture_that_cannot_be_loaded_leaves_the_entries_as_they_were()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        var offers = await PreviewsAsync(admin, id, "gog:7");
        var shot = await IdAsync(admin, offers, "screenshots", "gogsmall");
        var nfo = await File.ReadAllBytesAsync(NfoOf(server), Ct);

        web.Failures["images.gog-statics.com"] = HttpStatusCode.ServiceUnavailable;
        var response = await PutAsync(admin, id,
            new MatchChange(null, "entries", Texts: ["gog:7"], Picks: new PicturePicks(Screenshots: [shot])));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(["steam:1"], (await PageAsync(admin, id)).Match.Texts.Select(l => l.Source));
        Assert.Equal(nfo, await File.ReadAllBytesAsync(NfoOf(server), Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_in_the_way_leaves_the_entries_as_they_were(bool isOwn)
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(FolderOf(server)).FullName;
        if (!isOwn)
            await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("mine"), Ct);
        var (admin, id) = await LoadedAsync(server);
        if (isOwn)
            await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("mine"), Ct);
        var offers = await PreviewsAsync(admin, id, "steam:1");
        var logo = await IdAsync(admin, offers, "logo", "picklogo-thumb");
        var before = await PageAsync(admin, id);
        var change = new MatchChange(null, "entries", Texts: ["steam:1", "gog:7"], Picks: new PicturePicks(Logo: [logo]));

        var response = await PutAsync(admin, id, change);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Logo", await ProblemAsync(response));
        var after = await PageAsync(admin, id);
        Assert.Equal((before.Match.State, before.Description), (after.Match.State, after.Description));
        Assert.Equal(["steam:1"], after.Match.Texts.Select(l => l.Source));
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "logo.jpg"));

        // Replacing all pictures covers the chosen ones, but never own ones.
        response = await PutAsync(admin, id, change with { ReplacePictures = true });
        Assert.Equal(isOwn ? HttpStatusCode.BadRequest : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(PictureOf(isOwn ? "mine" : "picklogo"), await FileAsync(server, "logo.jpg"));
    }

    [Fact]
    public async Task A_removed_entry_takes_its_picks_along()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var chosen = await ChosenAsync(admin, id);
        await PickAsync(admin, id, chosen);

        // Only another order.
        await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["gog:7", "steam:1"]));
        await AssertChosenAsync(server);

        // GOG goes, and with it one of the screenshots.
        await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["steam:1"]));
        Assert.Equal(["01.jpg"], Shots(server));
        Assert.Equal(PictureOf("shot1-2"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
        Assert.Equal(PictureOf("header1"), await FileAsync(server, "cover.jpg"));
        Assert.Equal([chosen.Screenshots![1]], (await KindAsync(admin, id, "screenshots")).Picked);

        // Steam goes. What is from SteamGridDB stays.
        await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["gog:7"]));
        Assert.Equal(["logo"], Picked(server).Select(e => (string?)e.Attribute("kind")));
        Assert.Equal(PictureOf("gogcover"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("picklogo"), await FileAsync(server, "logo.jpg"));
        Assert.Equal(PictureOf("goglarge"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
    }

    [Fact]
    public async Task A_changed_screenshot_ends_all_of_them_when_an_entry_goes()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        await PickAsync(admin, id, await ChosenAsync(admin, id));
        var own = Path.Join(FolderOf(server), "Screenshots", "02.jpg");
        await File.WriteAllBytesAsync(own, PictureOf("mine"), Ct);

        await MatchAsync(admin, id, new MatchChange(null, "entries", Texts: ["steam:1"]));
        Assert.Empty((await KindAsync(admin, id, "screenshots")).Picked);
        Assert.Equal(PictureOf("mine"), await File.ReadAllBytesAsync(own, Ct));
        Assert.Equal(["02.jpg"], Shots(server));
    }

    [Fact]
    public async Task Pictures_of_other_entries_are_refused()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await BothShopsAsync(server);
        var shot = await IdAsync(admin, await OffersAsync(admin, id), "screenshots", "gogsmall");

        var response = await PutAsync(admin, id,
            new MatchChange(null, "entries", Texts: ["steam:1"], Picks: new PicturePicks(Screenshots: [shot])));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Dieses Bild wird nicht angeboten. Lade die Auswahl neu und wähle noch einmal.", await ProblemAsync(response));
        Assert.Equal(["steam:1", "gog:7"], (await PageAsync(admin, id)).Match.Texts.Select(l => l.Source));
        Assert.Empty(Picked(server));
    }

    [Fact]
    public async Task Choosing_pictures_alone_leaves_the_texts_and_entries()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var before = await PageAsync(admin, id);
        var cover = await IdAsync(admin, await OffersAsync(admin, id), "cover", "header1");

        var page = await MatchAsync(admin, id, new MatchChange(
            "steam:2", "pictures", Texts: ["steam:2"], Picks: new PicturePicks(Cover: [cover])));
        Assert.Equal((before.Description, before.Match.State, before.Match.Source),
            (page.Description, page.Match.State, page.Match.Source));
        Assert.Equal(PictureOf("header1"), await FileAsync(server, "cover.jpg"));
    }

    [Fact]
    public async Task The_page_learns_of_an_own_text()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        Assert.False((await DetailsAsync(admin, id)).OwnText);

        var document = XDocument.Load(NfoOf(server));
        document.Root!.Element("description")!.Value = "Mein Text.";
        document.Save(NfoOf(server));
        await ScanAsync(admin);

        Assert.True((await DetailsAsync(admin, id)).OwnText);
    }
}
