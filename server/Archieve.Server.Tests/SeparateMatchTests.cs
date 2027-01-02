using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>Several entries for a game, and other ones for its pictures than for its texts.</summary>
public class SeparateMatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    // Steam has "Alpha" twice and a game of another name. GOG has "Alpha" and another name too.
    private static FakeWeb Web()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"},{"id":2,"name":"Alpha"}]}""",
            ["catalog.gog.com/v1/catalog"] = """
                {"products":[{"id":"7","title":"Alpha","slug":"alpha","releaseDate":"2000.01.01",
                  "coverVertical":"https://images.gog-statics.com/gogcover.jpg"},
                  {"id":"8","title":"Delta","slug":"delta"}]}
                """,
        };
        AddSteam(web, 1, "Alpha", 2000);
        AddSteam(web, 2, "Alpha", 2020);
        AddSteam(web, 3, "Gamma", 1995);
        AddGog(web, 7, "Alpha");
        AddGog(web, 8, "Delta");
        return web;
    }

    private static void AddSteam(FakeWeb web, int id, string name, int year)
    {
        foreach (var language in new[] { "german", "english" })
            web[$"store.steampowered.com/api/appdetails?appids={id}&l={language}"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [$"{id}"] = new
                {
                    data = new
                    {
                        name, short_description = $"Text {id} {language}.", release_date = new { date = $"1. Okt. {year}" },
                        genres = new[] { new { description = $"Genre {id}" } }, developers = new[] { $"Studio {id}" },
                        screenshots = new[] { new { path_full = $"https://shared.akamai.steamstatic.com/shot{id}.jpg" } },
                    },
                },
            });
        web[$"shared.akamai.steamstatic.com/shot{id}.jpg"] = $"bild:shot{id}";
        foreach (var (file, kind) in new[] { ("library_600x900.jpg", "cover"), ("library_hero.jpg", "banner"), ("logo.png", "logo") })
            web[$"shared.akamai.steamstatic.com/store_item_assets/steam/apps/{id}/{file}"] = $"bild:{kind}{id}";
    }

    private static void AddGog(FakeWeb web, int id, string name)
    {
        web[$"api.gog.com/products/{id}"] = $$$"""
            {"title":"{{{name}}}","slug":"{{{name.ToLowerInvariant()}}}","release_date":"2000-01-01",
             "description":{"full":"Das ist der Text von GOG {{{id}}}."},
             "screenshots":[{"formatted_images":[{"formatter_name":"ggvgl_2x","image_url":"https://images.gog-statics.com/gogshot{{{id}}}.jpg"}]}]}
            """;
        web[$"images.gog-statics.com/gogshot{id}.jpg"] = $"bild:gogshot{id}";
        web["images.gog-statics.com/gogcover.jpg"] = "bild:gogcover";
    }

    private static async Task<(HttpClient Admin, Guid Id)> LoadedAsync(TestServer server)
    {
        var (admin, id) = await AddGameAsync(server, "Alpha (2000)");
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);
        return (admin, id);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient admin, Guid id, MatchChange change) =>
        admin.PutAsJsonAsync($"/api/games/{id}/match", change, Ct);

    private static async Task<GamePage> ChooseAsync(HttpClient admin, Guid id, MatchChange change)
    {
        var response = await PutAsync(admin, id, change);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
    }

    private static Task<GamePage> ChooseAsync(HttpClient admin, Guid id, List<string> texts, List<string>? pictures = null) =>
        ChooseAsync(admin, id, new MatchChange(null, "entries", Texts: texts, Pictures: pictures));

    private static string FolderOf(TestServer server) => Path.Join(server.Games, "Alpha (2000)");

    private static async Task<byte[]> FileAsync(TestServer server, string name) =>
        await File.ReadAllBytesAsync(Path.Join(FolderOf(server), name), Ct);

    private static string NfoOf(TestServer server) => Path.Join(FolderOf(server), "game.nfo");

    private static XElement Nfo(TestServer server) => XDocument.Load(NfoOf(server)).Root!;

    private static string[] Sources(List<LinkInfo> links) => [.. links.Select(l => l.Source)];

    private static List<string> Asked(FakeWeb web)
    {
        lock (web.Log)
            return [.. web.Log.Select(r => r.Address.AbsoluteUri)];
    }

    private static void ForgetRequests(FakeWeb web)
    {
        lock (web.Log)
            web.Log.Clear();
    }

    [Fact]
    public async Task Other_pictures_leave_the_texts_and_the_own_pictures_alone()
    {
        var web = Web();
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var folder = Directory.CreateDirectory(FolderOf(server)).FullName;
        await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("mine"), Ct);
        var (admin, id) = await LoadedAsync(server);
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var before = await PageAsync(admin, id);
        Assert.NotNull(before.DescriptionBy);
        ForgetRequests(web);

        var page = await ChooseAsync(admin, id, ["steam:1"], ["steam:2"]);
        Assert.Equal((before.Description, before.DescriptionBy, before.DescriptionSources, "Genre 1", "Studio 1", "manual"),
            (page.Description, page.DescriptionBy, page.DescriptionSources, page.Genre, page.Developer, page.Match.State));
        Assert.Equal(["steam:1"], Sources(page.Match.Texts));
        Assert.Equal(["steam:2"], Sources(page.Match.Pictures));
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("banner2"), await FileAsync(server, "banner.jpg"));
        Assert.Equal(PictureOf("shot2"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "logo.jpg"));
        Assert.NotEqual(before.Pictures, page.Pictures);
        Assert.DoesNotContain(Asked(web), a => a.Contains("l=english", StringComparison.Ordinal));
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task Other_texts_leave_chosen_pictures_untouched()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        string[] files = ["cover.jpg", "banner.jpg", "logo.jpg", Path.Join("Screenshots", "01.jpg")];
        var written = files.Select(f => File.GetLastWriteTimeUtc(Path.Join(FolderOf(server), f))).ToList();
        var record = Nfo(server).Element("pictures")!.ToString();
        var before = await PageAsync(admin, id);
        ForgetRequests(web);

        var page = await ChooseAsync(admin, id, ["gog:7"], ["steam:1"]);
        Assert.Equal("Das ist der Text von GOG 7.", page.Description);
        Assert.Null(page.Genre);
        Assert.Equal((before.Cover, before.Logo), (page.Cover, page.Logo));
        Assert.Equal(before.Pictures, page.Pictures);
        Assert.All(files, f => Assert.True(File.Exists(Path.Join(FolderOf(server), f))));
        Assert.Equal(written, files.Select(f => File.GetLastWriteTimeUtc(Path.Join(FolderOf(server), f))));
        Assert.Equal(record, Nfo(server).Element("pictures")!.ToString());
        Assert.DoesNotContain(Asked(web), a => a.Contains(".jpg", StringComparison.Ordinal) || a.Contains(".png", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Chosen_entries_give_texts_even_if_their_titles_do_not_fit()
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await LoadedAsync(server);

        var page = await ChooseAsync(admin, id, ["gog:8", "steam:3"]);
        Assert.Equal(("Das ist der Text von GOG 8.", "gog:8"), (page.Description, page.Match.Source));
        Assert.Equal(["gog:8", "steam:3"], Sources(page.Match.Texts));
        Assert.Equal(["Delta", "Gamma"], page.Match.Texts.Select(l => l.Name));
        // Genre, developer and year are the leading entry's alone.
        Assert.Null(page.Developer);
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var sources = Assert.Single(writer.Calls).Sources.Select(t => t.Source).Distinct().ToList();
        Assert.Equal(["gog:8", "steam:3"], sources);

        var source = Nfo(server).Elements("source").ToList();
        Assert.Equal(["gog:8", "steam:3"], source.Select(e => e.Value));
        Assert.Equal(("manual", "gog:8 steam:3"), ((string?)source[0].Attribute("match"), (string?)source[0].Attribute("written")));
        Assert.Empty(source[1].Attributes());
    }

    [Fact]
    public async Task Later_picture_entries_only_fill_gaps()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);

        await ChooseAsync(admin, id, ["steam:1"], ["gog:7", "steam:2"]);
        Assert.Equal(PictureOf("gogcover"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("banner2"), await FileAsync(server, "banner.jpg"));
        Assert.Equal(PictureOf("logo2"), await FileAsync(server, "logo.jpg"));
        var shots = Directory.GetFiles(Path.Join(FolderOf(server), "Screenshots"));
        Assert.Equal(PictureOf("gogshot7"), await File.ReadAllBytesAsync(Assert.Single(shots), Ct));
    }

    [Fact]
    public async Task Chosen_pictures_come_from_no_other_entry()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);

        var page = await ChooseAsync(admin, id, ["steam:1"], ["gog:7"]);
        Assert.Equal(PictureOf("gogcover"), await FileAsync(server, "cover.jpg"));
        Assert.Null(page.Logo);
        Assert.Single(page.Pictures);
        Assert.False(File.Exists(Path.Join(FolderOf(server), "banner.jpg")));
    }

    [Fact]
    public async Task Both_lists_survive_a_new_database()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var page = await ChooseAsync(admin, id, ["steam:1", "gog:8"], ["gog:7", "steam:2"]);
        var cover = await FileAsync(server, "cover.jpg");

        var web = Web();
        await using var second = new TestServer(web: web);
        Directory.Move(FolderOf(server), FolderOf(second));
        var (admin2, _) = await AddGameAsync(second, "Alpha (2000)");
        await Fetcher(second).FetchNextAsync(Ct);
        await TestServer.WaitForBackgroundAsync(admin2);

        var again = await PageAsync(admin2, id);
        Assert.Equal(page.Match.Texts, again.Match.Texts);
        Assert.Equal(page.Match.Pictures, again.Match.Pictures);
        Assert.Equal((page.Description, "manual"), (again.Description, again.Match.State));
        Assert.Equal(cover, await FileAsync(second, "cover.jpg"));
        Assert.DoesNotContain(Asked(web), a => a.Contains(".jpg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Entries_changed_by_hand_count()
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await LoadedAsync(server);
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var before = await PageAsync(admin, id);

        async Task<GamePage> EditAsync(Action<XElement> edit)
        {
            var document = XDocument.Load(NfoOf(server));
            edit(document.Root!);
            document.Save(NfoOf(server));
            await ScanAsync(admin);
            return await LoadAsync(admin, id);
        }

        var page = await EditAsync(root => root.Add(new XElement("picturesource", "steam:2")));
        Assert.Equal((before.Description, before.DescriptionBy, "sure"), (page.Description, page.DescriptionBy, page.Match.State));
        Assert.Equal(["steam:2"], Sources(page.Match.Pictures));
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("shot2"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));

        page = await EditAsync(root => root.Element("source")!.AddAfterSelf(
            new XElement("source", "gog:8"), new XElement("source", "unsinn"), new XElement("source", "gog:8")));
        Assert.Equal("manual", page.Match.State);
        Assert.Equal(["steam:1", "gog:8"], Sources(page.Match.Texts));
        Assert.Equal(["steam:2"], Sources(page.Match.Pictures));
        Assert.Null(page.DescriptionBy);
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(["steam:1", "gog:8"], Nfo(server).Elements("source").Select(e => e.Value));

        // An empty element: the pictures follow the texts again.
        page = await EditAsync(root => root.Element("picturesource")!.Value = "");
        Assert.Empty(page.Match.Pictures);
        Assert.Equal(PictureOf("cover1"), await FileAsync(server, "cover.jpg"));
        Assert.Equal("", Nfo(server).Element("picturesource")!.Value);
    }

    [Fact]
    public async Task The_file_of_a_game_with_one_entry_stays_as_it_was()
    {
        await using var server = new TestServer(web: Web());
        var (_, id) = await LoadedAsync(server);
        var source = Assert.Single(Nfo(server).Elements("source"));
        Assert.Equal(("steam:1", "sure", "steam:1", 2),
            (source.Value, (string?)source.Attribute("match"), (string?)source.Attribute("written"), source.Attributes().Count()));
        Assert.Null(Nfo(server).Element("picturesource"));
        var content = await File.ReadAllBytesAsync(NfoOf(server), Ct);

        await using var second = new TestServer(web: Web());
        Directory.Move(FolderOf(server), FolderOf(second));
        var (admin2, _) = await AddGameAsync(second, "Alpha (2000)");
        await Fetcher(second).FetchNextAsync(Ct);
        await TestServer.WaitForBackgroundAsync(admin2);
        Assert.Equal(content, await File.ReadAllBytesAsync(NfoOf(second), Ct));

        // New elements get lines of their own.
        await ChooseAsync(admin2, id, ["steam:1", "gog:8"], ["steam:2"]);
        Assert.Contains("</source>\n  <source>gog:8</source>\n", await File.ReadAllTextAsync(NfoOf(second), Ct));
        Assert.Contains("\n  <picturesource written=\"steam:2\">steam:2</picturesource>\n", await File.ReadAllTextAsync(NfoOf(second), Ct));
    }

    [Theory]
    [InlineData("entry", "steam:2")]
    [InlineData("auto", null)]
    [InlineData("none", null)]
    public async Task Other_ways_to_choose_clear_both_lists(string mode, string? source)
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await ChooseAsync(admin, id, ["steam:1", "gog:8"], ["gog:7"]);

        var page = await ChooseAsync(admin, id, new MatchChange(source, mode));
        Assert.Empty(page.Match.Pictures);
        Assert.Equal(mode == "none" ? [] : [source ?? "steam:1"], Sources(page.Match.Texts));
        Assert.Single(Nfo(server).Elements("source"));
        Assert.Equal("", Nfo(server).Element("picturesource")!.Value);
    }

    [Fact]
    public async Task The_same_entries_for_both_mean_that_the_pictures_follow()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);

        var page = await ChooseAsync(admin, id, ["steam:1", "gog:8"], ["steam:1", "gog:8"]);
        Assert.Empty(page.Match.Pictures);
        Assert.Null(Nfo(server).Element("picturesource"));
    }

    [Fact]
    public async Task Lists_that_make_no_sense_are_refused()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        List<string> six = [.. Enumerable.Range(1, 6).Select(n => $"steam:{n}")];

        foreach (var (texts, pictures) in new (List<string>?, List<string>?)[]
        {
            (null, null), ([], ["steam:1"]), (six, null), (["steam:1"], six), (["steam:1", "steam:1"], null),
            (["steam:1"], ["gog:7", "gog:7"]), (["steam:x"], null), (["steam:99"], null), (["steam:1"], ["gog:99"]),
        })
        {
            var answer = await PutAsync(admin, id, new MatchChange(null, "entries", Texts: texts, Pictures: pictures));
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        }
        foreach (var change in new MatchChange[]
        {
            new("wikidata:Q1", "entry"),
            new(null, "entries", Texts: ["wikidata:Q1"]),
            new(null, "entries", Texts: ["steam:1"], Pictures: ["wikidata:Q1"]),
        })
        {
            var refused = await PutAsync(admin, id, change);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche.",
                (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
        }
        var page = await PageAsync(admin, id);
        Assert.Equal(("sure", "steam:1"), (page.Match.State, page.Match.Source));
    }

    [Fact]
    public async Task A_second_entry_fulfils_a_wish()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        (await anna.PostAsJsonAsync("/api/wishes", new WishRequest("steam:3"), Ct)).EnsureSuccessStatusCode();
        Directory.CreateDirectory(FolderOf(server));
        await File.WriteAllBytesAsync(Path.Combine(FolderOf(server), "v1.0.zip"), [], Ct);
        await ScanAsync(admin);
        var id = Assert.Single((await TestServer.AllGamesAsync(admin)).Games).Id;
        await TestServer.ReleaseAsync(admin, id);

        await ChooseAsync(admin, id, ["steam:1", "steam:3"]);

        var wish = Assert.Single((await anna.GetFromJsonAsync<List<WishInfo>>("/api/wishes", Ct))!);
        Assert.Equal(("done", id), (wish.State, wish.Game!.Id));
    }

    [Fact]
    public async Task Wikidata_is_not_offered_and_assigned_entries_are_never_lost()
    {
        var web = Web();
        web["www.wikidata.org/w/api.php?srsearch=Alpha haswbstatement:P31=Q7889"] = """{"query":{"search":[{"title":"Q5"}]}}""";
        web["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q5"] = """
            {"entities":{"Q5":{"labels":{"de":{"value":"Alpha"}},
              "claims":{"P1733":[{"mainsnak":{"datavalue":{"value":"1"}}}]}}}}
            """;
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);

        var details = (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;
        Assert.DoesNotContain(details.Candidates, c => c.Source.StartsWith("wikidata:", StringComparison.Ordinal));
        Assert.Equal(["steam:1"], details.Texts.Select(c => c.Source));
        Assert.Empty(details.Pictures);
        var found = (await admin.GetFromJsonAsync<CandidateSearch>($"/api/games/{id}/match/search?query=Alpha", Ct))!;
        Assert.DoesNotContain(found.Candidates, c => c.Source.StartsWith("wikidata:", StringComparison.Ordinal));

        await ChooseAsync(admin, id, ["steam:1", "gog:8"], ["steam:3"]);
        web.Failures["api.gog.com"] = HttpStatusCode.ServiceUnavailable;
        web.Failures["store.steampowered.com"] = HttpStatusCode.ServiceUnavailable;
        // A restart would forget what was just looked up, a search by hand does the same for these.
        foreach (var source in new[] { "gog:8", "steam:3" })
            await admin.GetAsync($"/api/games/{id}/match/search?query={source}", Ct);
        details = (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;
        Assert.Equal(["steam:1", "gog:8"], details.Texts.Select(c => c.Source));
        var picture = Assert.Single(details.Pictures);
        Assert.Equal(("steam:3", "Gamma", false), (picture.Source, picture.Title, picture.Fits));
        Assert.Equal("Delta", details.Texts[1].Title);
    }

    [Fact]
    public async Task Screenshots_that_fail_are_tried_again()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);

        web.Failures["images.gog-statics.com"] = HttpStatusCode.ServiceUnavailable;
        await ChooseAsync(admin, id, ["steam:1"], ["gog:7"]);
        Assert.False(Directory.Exists(Path.Join(FolderOf(server), "Screenshots"))
            && Directory.EnumerateFiles(Path.Join(FolderOf(server), "Screenshots")).Any());

        web.Failures.Clear();
        server.Clock.Advance(Library.SourcePauses.Length);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.Equal(PictureOf("gogshot7"), await FileAsync(server, Path.Join("Screenshots", "01.jpg")));
    }
}
