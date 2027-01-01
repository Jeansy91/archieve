using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

public class DescriptionTests
{
    private const string German = "Rätsel mit Portalen.\n\nDu bist in einem Labor und suchst den Ausgang.\n\n- Eine Portalkanone";
    private const string English = "Puzzles with portals.\n\nYou are in a lab and look for the exit.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static string Steam(string summary, string about) => """
        {"400":{"success":true,"data":{"name":"Portal","short_description":"SUMMARY","about_the_game":"ABOUT",
          "genres":[{"description":"Action"}],"developers":["Valve"],"release_date":{"date":"10. Okt. 2007"},
          "screenshots":[{"path_full":"https://shared.akamai.steamstatic.com/0.jpg"}]}}}
        """.Replace("SUMMARY", summary).Replace("ABOUT", about);

    internal static FakeWeb Web() => new()
    {
        ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":400,"name":"Portal"}]}""",
        ["store.steampowered.com/api/appdetails?l=german"] = Steam(
            "Rätsel mit Portalen.",
            "<p>Achtung: Nur mit Maus.</p><h2></h2><img src=x><p>Du bist in einem Labor und suchst den Ausgang.</p>"
            + "<ul><li>Eine Portalkanone</li></ul><p>Setz es auf deine Wunschliste!</p><h2>Season Pass</h2>"),
        ["store.steampowered.com/api/appdetails?l=english"] = Steam(
            "Puzzles with portals.", "<p>You are in a lab and look for the exit.</p><p>Join our Discord.</p>"),
        ["shared.akamai.steamstatic.com/0.jpg"] = "bild",

        ["catalog.gog.com/v1/catalog"] = """{"products":[{"id":"9","title":"Portal","slug":"portal"}]}""",
        ["api.gog.com/products/9?locale=de-DE"] = """{"title":"Portal","slug":"portal","description":{"lead":"Kurz","full":"<p>Der Text von GOG.</p>"}}""",
        ["api.gog.com/products/9?locale=en-US"] = """{"title":"Portal","slug":"portal","description":{"lead":"Short","full":"<p>The text of GOG.</p>"}}""",

        ["www.wikidata.org/w/api.php?srsearch=haswbstatement:P1733=400"] = """{"query":{"search":[{"title":"Q1"}]}}""",
        ["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q1"] = """
            {"entities":{"Q1":{"sitelinks":{"dewiki":{"title":"Portal (Computerspiel)"},"enwiki":{"title":"Portal (video game)"}}}}}
            """,
        ["de.wikipedia.org/w/api.php?titles=Portal (Computerspiel)"] =
            """{"query":{"pages":[{"extract":"Portal ist ein Computerspiel von Valve."}]}}""",
        ["en.wikipedia.org/w/api.php?titles=Portal (video game)"] =
            """{"query":{"pages":[{"extract":"Portal is a video game by Valve."}]}}""",
    };

    internal sealed class FakeWriter : IDescriptionWriter
    {
        public bool IsConfigured { get; set; } = true;
        public Exception? Failure { get; set; }
        public List<(string Title, IReadOnlyList<SourceText> Sources)> Calls { get; } = [];

        public Task<GameTexts?> WriteAsync(string title, string? edition, IReadOnlyList<SourceText> sources, CancellationToken ct)
        {
            Calls.Add((title, sources));
            return Failure is not null
                ? Task.FromException<GameTexts?>(Failure)
                : Task.FromResult<GameTexts?>(new GameTexts(
                    new GameText("", "Ein *Rätsel*.",
                        [new GameSection("Spielprinzip", "Portale setzen.", [new GamePoint("", "Eine Kanone"), new GamePoint(" ", " ")])], ""),
                    new GameText("", "A puzzle.", [], ""), "Testmodell"));
        }
    }

    private const string WrittenGerman = "Ein \\*Rätsel\\*.\n\n## Spielprinzip\n\nPortale setzen.\n\n- Eine Kanone";

    internal static async Task<(HttpClient Admin, Guid Id)> AddGameAsync(TestServer server, string title = "Portal")
    {
        Directory.CreateDirectory(Path.Combine(server.Games, title));
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        return (admin, Assert.Single((await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games).Id);
    }

    internal static async Task ScanAsync(HttpClient admin)
    {
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        while ((await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.CoversLoading)
            await Task.Delay(20, Ct);
    }

    internal static async Task<GamePage> PageAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!;

    internal static async Task<GamePage> LoadAsync(HttpClient client, Guid id)
    {
        (await client.PostAsync($"/api/games/{id}/details", null, Ct)).EnsureSuccessStatusCode();
        return await PageAsync(client, id);
    }

    internal static DetailsFetcher Fetcher(TestServer server) => server.Services.GetRequiredService<DetailsFetcher>();

    private static async Task EditAsync(HttpClient client, Guid id, string? text, string? language) =>
        (await client.PutAsJsonAsync($"/api/games/{id}/description", new DescriptionChange(text, language), Ct))
            .EnsureSuccessStatusCode();

    private static Task<HttpResponseMessage> SpeakAsync(HttpClient client, string? language) =>
        client.PutAsJsonAsync("/api/account/description-language", new LanguageChange(language), Ct);

    private static string NfoOf(TestServer server) => Path.Combine(server.Games, "Portal", "game.nfo");

    private static void EditNfo(TestServer server, Action<XElement> edit)
    {
        var document = XDocument.Load(NfoOf(server));
        edit(document.Root!);
        document.Save(NfoOf(server));
    }

    [Fact]
    public async Task Texts_of_all_sources_are_collected_in_both_languages()
    {
        var web = Web();
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server);

        // The page does not wait for the writer.
        var page = await LoadAsync(admin, id);
        Assert.Empty(writer.Calls);
        Assert.Equal(new Descriptions(new(German, false), new(English, false)), page.Descriptions);
        Assert.Equal((German, "de", null), (page.Description, page.DescriptionLanguage, page.DescriptionBy));
        Assert.Equal("steam:400 gog:9 wikipedia:de:Portal_(Computerspiel) wikipedia:en:Portal_(video_game)", page.DescriptionSources);
        Assert.All(web.Log.Where(r => r.Address.Host.Contains("wiki")),
            r => Assert.Equal("Archieve/1.0 (self-hosted game library; +https://github.com/Jeansy91/archieve)", r.Agent));

        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var (title, sources) = Assert.Single(writer.Calls);
        Assert.Equal("Portal", title);
        Assert.Equal(["de", "en", "de", "en", "de", "en"], sources.Select(s => s.Language));
    }

    [Fact]
    public async Task English_in_place_of_German_counts_as_missing_and_each_language_stands_in_for_the_other()
    {
        var web = Web();
        var english = Steam("Build an empire and lead it to the top of the world.", "");
        web["store.steampowered.com/api/appdetails?l=german"] = english;
        web["store.steampowered.com/api/appdetails?l=english"] = english;
        web["catalog.gog.com/v1/catalog"] = "{}";
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server);
        var page = await LoadAsync(admin, id);
        Assert.Equal("Portal ist ein Computerspiel von Valve.", page.Descriptions.De.Text);
        Assert.StartsWith("Build an empire", page.Descriptions.En.Text);

        // Without any German text.
        web["de.wikipedia.org/w/api.php?titles=Portal (Computerspiel)"] = "{}";
        await using var second = new TestServer(web: web);
        var (admin2, id2) = await AddGameAsync(second);
        page = await LoadAsync(admin2, id2);
        Assert.Null(page.Descriptions.De.Text);
        Assert.Equal((page.Descriptions.En.Text, "en"), (page.Description, page.DescriptionLanguage));
        // Saving what is shown does not make it a German text.
        await EditAsync(admin2, id2, page.Description, null);
        Assert.Null((await PageAsync(admin2, id2)).Descriptions.De.Text);
    }

    [Fact]
    public async Task German_stands_in_for_missing_English()
    {
        var web = Web();
        web["store.steampowered.com/api/appdetails?l=english"] = "{}";
        web["catalog.gog.com/v1/catalog"] = "{}";
        web["en.wikipedia.org/w/api.php?titles=Portal (video game)"] = "{}";
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server);
        await SpeakAsync(admin, "en");

        var page = await LoadAsync(admin, id);
        Assert.Null(page.Descriptions.En.Text);
        Assert.Equal((German, "de"), (page.Description, page.DescriptionLanguage));
    }

    [Fact]
    public async Task Everybody_chooses_their_own_language()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await AddGameAsync(server);
        var (member, user) = await server.CreateMemberAsync(admin, "Mia");
        Assert.Equal("de", user.DescriptionLanguage);
        await LoadAsync(admin, id);

        Assert.Equal(HttpStatusCode.NoContent, (await SpeakAsync(member, "en")).StatusCode);
        Assert.Equal("en", (await member.GetFromJsonAsync<Status>("/api/status", Ct))!.User!.DescriptionLanguage);
        var page = await PageAsync(member, id);
        Assert.Equal((English, "en"), (page.Description, page.DescriptionLanguage));
        Assert.Equal("de", (await PageAsync(admin, id)).DescriptionLanguage);

        foreach (var language in new[] { "fr", "EN", "", null })
        {
            var response = await SpeakAsync(member, language);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("Englisch", await response.Content.ReadAsStringAsync(Ct));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await SpeakAsync(server.CreateClient(), "en")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"/api/games/{id}/description", new DescriptionChange("x", "fr"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Own_texts_survive_new_lookups_and_the_writer()
    {
        var web = Web();
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server);
        await EditAsync(admin, id, "Mein Text", null);
        await EditAsync(admin, id, "My text", "en");

        await LoadAsync(admin, id);
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var page = await PageAsync(admin, id);
        Assert.Equal(new Descriptions(new("Mein Text", true), new("My text", true)), page.Descriptions);
        Assert.True(page.HasOwnDescription);

        await EditAsync(admin, id, null, "en");
        page = await PageAsync(admin, id);
        Assert.Equal(new Descriptions(new("Mein Text", true), new("A puzzle.", false)), page.Descriptions);
        await EditAsync(admin, id, "", null);
        Assert.Equal(WrittenGerman, (await PageAsync(admin, id)).Description);
    }

    [Fact]
    public async Task Texts_edited_in_the_nfo_are_own_ones()
    {
        var writer = new FakeWriter { IsConfigured = false };
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await AddGameAsync(server);
        await LoadAsync(admin, id);
        Assert.Null(XDocument.Load(NfoOf(server)).Root!.Element("founddescription"));

        EditNfo(server, game =>
        {
            game.Element("description")!.Value = "Von Hand";
            game.Element("description_en")!.Value = "By hand";
        });
        writer.IsConfigured = true;
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var page = await PageAsync(admin, id);
        Assert.Equal(new Descriptions(new("Von Hand", true), new("By hand", true)), page.Descriptions);
        var nfo = XDocument.Load(NfoOf(server)).Root!;
        Assert.Equal(("Von Hand", WrittenGerman), (nfo.Element("description")!.Value, nfo.Element("founddescription")!.Value));
        Assert.Equal(("By hand", "A puzzle."), (nfo.Element("description_en")!.Value, nfo.Element("founddescription_en")!.Value));

        // An empty element that somebody fills, without a found text.
        await using var second = new TestServer(web: new FakeWeb());
        var (admin2, id2) = await AddGameAsync(second);
        await LoadAsync(admin2, id2);
        EditNfo(second, game => game.Element("description_en")!.Value = "Typed");
        await ScanAsync(admin2);
        Assert.Equal(new Descriptions(new(null, false), new("Typed", true)), (await PageAsync(admin2, id2)).Descriptions);
        await ScanAsync(admin2);
        await LoadAsync(admin2, id2);
        Assert.Equal(new("Typed", true), (await PageAsync(admin2, id2)).Descriptions.En);
    }

    [Theory]
    [InlineData("<source>steam:400</source><description>Alt</description>", false)]
    [InlineData("<description>Alt</description>", true)]
    [InlineData("<source>steam:400</source><description>Alt</description><founddescription>Gefunden</founddescription>", true)]
    public async Task Old_nfo_files_are_read_as_before(string content, bool isOwn)
    {
        var silent = new FakeWeb();
        await using var server = new TestServer(web: silent);
        var folder = Directory.CreateDirectory(Path.Combine(server.Games, "Portal")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "game.nfo"), $"<game>{content}</game>", Ct);
        var (admin, id) = await AddGameAsync(server);

        var page = await PageAsync(admin, id);
        Assert.Equal(new Descriptions(new("Alt", isOwn), new(null, false)), page.Descriptions);
    }

    [Fact]
    public async Task Both_languages_come_back_from_the_folder()
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await AddGameAsync(server);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        await EditAsync(admin, id, "My text", "en");
        var before = await PageAsync(admin, id);
        Assert.Equal(("Testmodell", WrittenGerman), (before.DescriptionBy, before.Description));

        var silent = new FakeWeb();
        var unused = new FakeWriter();
        await using var second = new TestServer(web: silent, writer: unused);
        Directory.Move(Path.Combine(server.Games, "Portal"), Path.Combine(second.Games, "Portal"));
        var (admin2, _) = await AddGameAsync(second);
        var after = await PageAsync(admin2, id);
        Assert.Equal(before.Descriptions, after.Descriptions);
        Assert.Equal((before.DescriptionBy, before.DescriptionSources), (after.DescriptionBy, after.DescriptionSources));
        // Banner and logo are still looked for, but no texts.
        await Fetcher(second).FetchNextAsync(Ct);
        Assert.False(await Fetcher(second).WriteNextAsync(Ct));
        Assert.DoesNotContain(silent.Log, r => r.Address.Host.Contains("wiki") || r.Address.Query.Contains("l=english"));
        Assert.Empty(unused.Calls);

        await EditAsync(admin2, id, null, "en");
        Assert.Equal("A puzzle.", (await PageAsync(admin2, id)).Descriptions.En.Text);
    }

    [Fact]
    public async Task Games_described_before_are_written_once_without_loading_pictures_again()
    {
        var web = Web();
        var writer = new FakeWriter { IsConfigured = false };
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.False(await Fetcher(server).FetchNextAsync(Ct));

        writer.IsConfigured = true;
        int Pictures() => web.Log.Count(r => r.Address.AbsolutePath == "/0.jpg");
        var pictures = Pictures();
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));
        Assert.False(await Fetcher(server).FetchNextAsync(Ct));
        Assert.Single(writer.Calls);
        Assert.Equal(pictures, Pictures());
        var page = await PageAsync(admin, id);
        Assert.Equal((WrittenGerman, "Testmodell", 1), (page.Description, page.DescriptionBy, page.Pictures.Count));

        // Looking again after a scan keeps the written text.
        await ScanAsync(admin);
        await Fetcher(server).FetchNextAsync(Ct);
        await Fetcher(server).WriteNextAsync(Ct);
        Assert.Single(writer.Calls);
        Assert.Equal(WrittenGerman, (await PageAsync(admin, id)).Description);
    }

    public static TheoryData<Exception> Failures => [new HttpRequestException(), new TaskCanceledException()];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task An_unreachable_writer_leaves_the_cleaned_text_and_gets_another_try(Exception failure)
    {
        var writer = new FakeWriter { Failure = failure };
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await AddGameAsync(server);

        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        var page = await PageAsync(admin, id);
        Assert.Equal((German, null, "Valve"), (page.Description, page.DescriptionBy, page.Developer));
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Single(writer.Calls);

        writer.Failure = null;
        server.Clock.Advance(TimeSpan.FromMinutes(10));
        // A round may have just ended.
        Assert.True(await Fetcher(server).WriteNextAsync(Ct) || await Fetcher(server).WriteNextAsync(Ct));
        Assert.Equal(WrittenGerman, (await PageAsync(admin, id)).Description);
    }

    [Fact]
    public async Task Without_any_text_the_writer_is_not_asked()
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: new FakeWeb(), writer: writer);
        var (admin, id) = await AddGameAsync(server);
        await LoadAsync(admin, id);
        await Fetcher(server).FetchNextAsync(Ct);
        await Fetcher(server).WriteNextAsync(Ct);
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Empty(writer.Calls);
        Assert.Null((await PageAsync(admin, id)).Description);
    }

    [Theory]
    [InlineData("api.gog.com")]
    [InlineData("de.wikipedia.org")]
    [InlineData("www.wikidata.org")]
    public async Task A_failing_additional_source_does_not_cost_what_Steam_knows(string host)
    {
        var web = Web();
        web.Failures[host] = HttpStatusCode.ServiceUnavailable;
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server);

        var page = await LoadAsync(admin, id);
        Assert.False(page.DetailsPending);
        Assert.Equal((German, "Valve", 1), (page.Description, page.Developer, page.Pictures.Count));
        // Nothing is written from half of the texts, and the source gets its pause.
        Assert.False(await Fetcher(server).FetchNextAsync(Ct));
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Empty(writer.Calls);

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Contains("gog:9 wikipedia:de:", (await PageAsync(admin, id)).DescriptionSources);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task Gog_games_are_found_on_Wikidata_by_the_address_of_their_shop_page()
    {
        var web = Web();
        web["store.steampowered.com/api/storesearch/"] = "{}";
        web["www.wikidata.org/w/api.php?srsearch=haswbstatement:P2725=game/portal"] = """{"query":{"search":[{"title":"Q1"}]}}""";
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server);

        var page = await LoadAsync(admin, id);
        Assert.Equal(new Descriptions(new("Der Text von GOG.", false), new("The text of GOG.", false)), page.Descriptions);
        Assert.Equal("gog:9 wikipedia:de:Portal_(Computerspiel) wikipedia:en:Portal_(video_game)", page.DescriptionSources);
    }

    [Fact]
    public async Task Games_that_no_shop_knows_are_searched_on_Wikipedia_by_title()
    {
        var web = Web();
        web["store.steampowered.com/api/storesearch/"] = "{}";
        web["catalog.gog.com/v1/catalog"] = "{}";
        web["www.wikidata.org/w/api.php?srsearch=Portal haswbstatement:P31=Q7889"] =
            """{"query":{"search":[{"title":"Q2"},{"title":"Q1"}]}}""";
        web["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q2|Q1"] = """
            {"entities":{"Q2":{"labels":{"en":{"value":"Portal 2"}},"sitelinks":{"dewiki":{"title":"Portal 2"}}},
              "Q1":{"sitelinks":{"dewiki":{"title":"Portal (Computerspiel)"}}}}}
            """;
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server);

        var page = await LoadAsync(admin, id);
        Assert.Equal("Portal ist ein Computerspiel von Valve.", page.Description);
        Assert.Equal("wikipedia:de:Portal_(Computerspiel)", page.DescriptionSources);
    }
}
