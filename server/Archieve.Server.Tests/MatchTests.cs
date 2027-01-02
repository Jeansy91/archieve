using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>Which game online a folder is.</summary>
public class MatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    // Steam has "Alpha" of 2000 and its remake of 2020, each with its own pictures and texts.
    private static FakeWeb Web()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"},{"id":2,"name":"Alpha"}]}""",
        };
        Add(web, 1, "Alpha", 2000);
        Add(web, 2, "Alpha", 2020);
        return web;
    }

    private static void Add(FakeWeb web, int id, string name, int year)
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

    private static async Task<(HttpClient Admin, Guid Id)> LoadedAsync(TestServer server, string folder = "Alpha (2000)")
    {
        var (admin, id) = await AddGameAsync(server, folder);
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);
        return (admin, id);
    }

    private static async Task<GamePage> ChooseAsync(HttpClient admin, Guid id, string? source, string mode = "entry", bool replace = false)
    {
        var response = await admin.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange(source, mode, replace), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
    }

    private static async Task<MatchList> MatchesAsync(HttpClient admin) => MatchList.Of(await TestServer.ManageAsync(admin));

    private static async Task<byte[]> FileAsync(TestServer server, string name, string folder = "Alpha (2000)") =>
        await File.ReadAllBytesAsync(Path.Join(server.Games, folder, name));

    private static bool Asked(FakeWeb web, string part)
    {
        lock (web.Log)
            return web.Log.Any(r => r.Address.AbsoluteUri.Contains(part, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_German_title_is_found_through_Wikidata()
    {
        var web = new FakeWeb
        {
            ["www.wikidata.org/w/api.php?srsearch=Die Gilde 2 haswbstatement:P31=Q7889"] = """{"query":{"search":[{"title":"Q5"}]}}""",
            ["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q5"] = """
                {"entities":{"Q5":{"labels":{"de":{"value":"Die Gilde 2"}},
                  "claims":{"P1733":[{"mainsnak":{"datavalue":{"value":"39680"}}}]}}}}
                """,
        };
        Add(web, 39680, "The Guild II", 2006);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Die Gilde 2 (2006)");

        var page = await PageAsync(admin, id);
        Assert.Equal(("steam:39680", "sure", "https://store.steampowered.com/app/39680/"),
            (page.Match.Source, page.Match.State, page.Match.Address));
        Assert.Equal("Text 39680 german.", page.Description);
        Assert.NotNull(page.Cover);
    }

    // Only Wikidata knows the German title.
    private static FakeWeb Guild()
    {
        var web = new FakeWeb
        {
            ["www.wikidata.org/w/api.php?srsearch=Die Gilde 2 haswbstatement:P31=Q7889"] = """{"query":{"search":[{"title":"Q5"}]}}""",
            ["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q5"] = """
                {"entities":{"Q5":{"labels":{"de":{"value":"Die Gilde 2"}},
                  "claims":{"P1733":[{"mainsnak":{"datavalue":{"value":"39680"}}}]}}}}
                """,
        };
        Add(web, 39680, "The Guild II", 2006);
        return web;
    }

    // Wikidata refuses the first requests and asks for 40 seconds, then answers like `web`.
    private static Func<int> Throttle(FakeWeb web, FakeWeb answers, int refused)
    {
        var requests = 0;
        web.Services["www.wikidata.org"] = async (request, _, ct) =>
        {
            if (Interlocked.Increment(ref requests) <= refused)
                return TooManyRequests(TimeSpan.FromSeconds(40));
            // `answers` outlives this request, so the invoker must not dispose it.
            using var rest = new HttpMessageInvoker(answers, disposeHandler: false);
            return await rest.SendAsync(request, ct);
        };
        return () => Volatile.Read(ref requests);
    }

    private static HttpResponseMessage TooManyRequests(TimeSpan retryAfter) =>
        new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(retryAfter) } };

    [Fact]
    public async Task A_refused_request_is_repeated_when_Wikidata_says()
    {
        var web = Guild();
        Throttle(web, Guild(), refused: 1);
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server, "Die Gilde 2 (2006)");
        Assert.Null((await PageAsync(admin, id)).Match.State);

        server.Clock.Advance(TimeSpan.FromSeconds(40));
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));

        var match = (await PageAsync(admin, id)).Match;
        Assert.Equal(("steam:39680", "sure"), (match.Source, match.State));
    }

    [Fact]
    public async Task A_second_refusal_in_a_row_pauses_for_longer()
    {
        var web = Guild();
        var requests = Throttle(web, Guild(), refused: int.MaxValue);
        await using var server = new TestServer(web: web);
        await AddGameAsync(server, "Die Gilde 2 (2006)");
        var pauses = server.Services.GetRequiredService<SourcePauses>();

        server.Clock.Advance(TimeSpan.FromSeconds(40));
        Assert.False(pauses.IsPaused("Wikipedia"));
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.Equal(2, requests());

        server.Clock.Advance(SourcePauses.Length - TimeSpan.FromSeconds(1));
        Assert.True(pauses.IsPaused("Wikipedia"));
        server.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(pauses.IsPaused("Wikipedia"));
    }

    [Fact]
    public async Task A_refusing_Wikidata_holds_up_only_what_Steam_cannot_prove()
    {
        var web = Web();
        web["store.steampowered.com/api/storesearch/?term=Beta"] = """{"items":[{"id":5,"name":"Beta"}]}""";
        Add(web, 5, "Beta", 2000);
        Throttle(web, new FakeWeb(), refused: int.MaxValue);
        await using var server = new TestServer(web: web);
        Directory.CreateDirectory(Path.Join(server.Games, "Alpha (2000)"));
        Directory.CreateDirectory(Path.Join(server.Games, "Beta (1990)"));
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var ids = (await TestServer.AllGamesAsync(admin)).Games
            .OrderBy(g => g.Title).Select(g => g.Id).ToList();

        var alpha = (await PageAsync(admin, ids[0])).Match;
        Assert.Equal(("steam:1", "sure"), (alpha.Source, alpha.State));
        Assert.Null((await PageAsync(admin, ids[1])).Match.State);

        // After enough failures in a row, the guess has to do.
        for (var round = 0; round < 3; round++)
        {
            server.Clock.Advance(SourcePauses.Length);
            while (await Fetcher(server).FetchNextAsync(Ct))
            {
                // Until nothing is left to fetch.
            }
        }
        var beta = (await PageAsync(admin, ids[1])).Match;
        Assert.Equal(("steam:5", "unsure"), (beta.Source, beta.State));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "unsure", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, true)]
    public async Task A_search_term_that_GOG_refuses_is_no_hit(HttpStatusCode status, string? state, bool paused)
    {
        var web = new FakeWeb();
        web.Failures["catalog.gog.com"] = status;
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Kupferhafen");

        Assert.Equal(state, (await PageAsync(admin, id)).Match.State);
        Assert.Equal(paused, server.Services.GetRequiredService<SourcePauses>().IsPaused("GOG"));
    }

    [Fact]
    public async Task Requests_to_Wikipedia_wait_for_the_limit()
    {
        var web = new FakeWeb();
        using var limit = new WikimediaLimit(permits: 2, window: TimeSpan.FromSeconds(2), reserve: 0);
        // Shorter than the wait, which must not count towards it.
        using var http = new HttpClient(web) { Timeout = TimeSpan.FromSeconds(1.5) };
        var wikipedia = new Wikipedia(http, limit, TimeProvider.System);
        await wikipedia.ByIdAsync("Q1", Ct);
        await wikipedia.ByIdAsync("Q2", Ct);

        var third = wikipedia.ByIdAsync("Q3", Ct);
        Assert.False(third.IsCompleted);
        Assert.Equal(2, web.Requests);
        await third.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(3, web.Requests);
    }

    [Theory]
    [InlineData("Alpha (2000)", "steam:1", "sure")]
    [InlineData("Alpha (2020)", "steam:2", "sure")]
    // Nothing says which of the two it is.
    [InlineData("Alpha", "steam:1", "unsure")]
    [InlineData("Alpha (1990)", "steam:1", "unsure")]
    public async Task The_year_decides_between_original_and_remake(string folder, string source, string state)
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server, folder);

        var match = (await PageAsync(admin, id)).Match;
        Assert.Equal((source, state), (match.Source, match.State));
    }

    [Fact]
    public async Task Another_spelling_is_tried_when_nothing_is_found()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/?term=Doom 3"] = """{"items":[{"id":3,"name":"DOOM 3"}]}""" };
        Add(web, 3, "DOOM 3", 2004);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Doom III (2004)");

        var match = (await PageAsync(admin, id)).Match;
        Assert.Equal(("steam:3", "sure"), (match.Source, match.State));
    }

    [Theory]
    [InlineData("Age of Empires - Definitive Edition (2018)", "Age of Empires Definitive Edition")]
    [InlineData("Age of Empires – Definitive Edition (2018)", "Age of Empires Definitive Edition")]
    [InlineData("Half-Life - Source (2004)", "Half-Life Source")]
    public async Task A_dash_standing_alone_is_not_searched_for(string folder, string query)
    {
        var name = query.Replace(" Definitive", ": Definitive").Replace(" Source", ": Source");
        var year = int.Parse(folder[^5..^1]);
        // Like Steam, which finds nothing for a term with a lone dash.
        var web = new FakeWeb
        {
            [$"store.steampowered.com/api/storesearch/?term={query}"] = JsonSerializer.Serialize(new { items = new[] { new { id = 7, name } } }),
        };
        Add(web, 7, name, year);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, folder);

        var match = (await PageAsync(admin, id)).Match;
        Assert.Equal(("steam:7", "sure"), (match.Source, match.State));
        Assert.True(Asked(web, $"like:{Uri.EscapeDataString(query)}&"));
        var details = (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;
        // The field of the picker keeps the title as it is.
        Assert.Equal(folder[..^7], details.SearchTerm);
    }

    [Fact]
    public async Task Unrelated_hits_of_GOG_are_dropped_and_the_closest_names_come_first()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] =
                """{"items":[{"id":1,"name":"The Guild II"},{"id":2,"name":"Alpha Centauri"},{"id":3,"name":"Alpha"}]}""",
            ["catalog.gog.com/v1/catalog"] = """
                {"products":[{"id":"1","title":"Endless Bundle","slug":"endless"},
                  {"id":"2","title":"Fallen Legion: The Definitive Edition","slug":"fallen"},
                  {"id":"3","title":"Alpha Protocol","slug":"protocol"},
                  {"id":"4","title":"Omega","slug":"omega"},
                  {"id":"5","title":"Alpha","slug":"alpha"}]}
                """,
            ["www.wikidata.org/w/api.php?srsearch=The Alpha Definitive Edition haswbstatement:P31=Q7889"] =
                """{"query":{"search":[{"title":"Q5"}]}}""",
            ["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q5"] = """
                {"entities":{"Q5":{"labels":{"de":{"value":"The Alpha"}},
                  "claims":{"P2725":[{"mainsnak":{"datavalue":{"value":"game/omega"}}}]}}}}
                """,
        };
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server, "The Alpha - Definitive Edition");

        var found = (await admin.GetFromJsonAsync<CandidateSearch>(
            $"/api/games/{id}/match/search?query={Uri.EscapeDataString("The Alpha - Definitive Edition")}", Ct))!;
        // The same name, then names that contain it or are contained, then the rest. "Omega" is linked by Wikidata.
        Assert.Equal(["gog:4", "steam:3", "gog:5", "steam:1", "steam:2", "gog:3", "wikidata:Q5"],
            found.Candidates.Select(c => c.Source));
    }

    [Fact]
    public async Task A_guess_is_shown_and_listed_until_an_admin_decides()
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await LoadedAsync(server, "Alpha");

        var item = Assert.Single((await MatchesAsync(admin)).Open);
        Assert.Equal((id, "steam:1", "Alpha"), (item.Id, item.Source, item.Suggestion));
        Assert.Equal("Alpha", item.Folder);
        Assert.NotNull(item.Cover);
        Assert.Equal("Text 1 german.", (await PageAsync(admin, id)).Description);
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));

        var details = (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;
        Assert.Equal(["steam:1", "steam:2"], details.Candidates.Select(c => c.Source));
        Assert.Equal(("steam:1", "Alpha", 0), (details.Current?.Source, details.SearchTerm, details.UnknownPictures));
        Assert.Equal("Alpha", details.Folder);

        // Choosing what is there only confirms it.
        Assert.Equal("manual", (await ChooseAsync(admin, id, "steam:1")).Match.State);
        Assert.Empty((await MatchesAsync(admin)).Open);
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task Another_entry_replaces_what_was_loaded_but_not_what_the_user_made()
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Alpha (2000)")).FullName;
        await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("mine"), Ct);
        var (admin, id) = await LoadedAsync(server);
        Assert.Equal(PictureOf("cover1"), await FileAsync(server, "cover.jpg"));
        (await admin.PutAsJsonAsync($"/api/games/{id}/description", new DescriptionChange("Mein Text", "en"), Ct)).EnsureSuccessStatusCode();
        var before = await PageAsync(admin, id);

        var page = await ChooseAsync(admin, id, "steam:2");
        Assert.Equal(("steam:2", "manual"), (page.Match.Source, page.Match.State));
        Assert.Equal("Text 2 german.", page.Descriptions.De.Text);
        Assert.Equal(new DescriptionText("Mein Text", true), page.Descriptions.En);
        // The year is the folder's, everything else follows the entry.
        Assert.Equal(("Genre 2", "Studio 2", 2000), (page.Genre, page.Developer, page.Year));
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("banner2"), await FileAsync(server, "banner.jpg"));
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "logo.jpg"));
        Assert.NotEqual(before.Pictures, page.Pictures);
        var shots = Directory.GetFiles(Path.Join(folder, "Screenshots"));
        Assert.Equal(PictureOf("shot2"), await File.ReadAllBytesAsync(Assert.Single(shots), Ct));
    }

    [Fact]
    public async Task A_picture_that_the_user_changed_since_stays()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await File.WriteAllBytesAsync(Path.Join(server.Games, "Alpha (2000)", "cover.jpg"), PictureOf("mine"), Ct);

        await ChooseAsync(admin, id, "steam:2", replace: true);
        Assert.Equal(PictureOf("mine"), await FileAsync(server, "cover.jpg"));
        Assert.Equal(PictureOf("banner2"), await FileAsync(server, "banner.jpg"));
    }

    [Theory]
    [InlineData(false, "mine")]
    [InlineData(true, "cover2")]
    public async Task Pictures_of_unknown_origin_are_only_replaced_on_request(bool replace, string expected)
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Alpha (2000)")).FullName;
        await File.WriteAllBytesAsync(Path.Join(folder, "cover.jpg"), PictureOf("mine"), Ct);
        // Replaced as well, once the new entry has one.
        await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("logo"), Ct);
        var (admin, id) = await LoadedAsync(server);
        var details = (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;
        Assert.Equal(2, details.UnknownPictures);

        await ChooseAsync(admin, id, "steam:2", replace: replace);
        Assert.Equal(PictureOf(expected), await FileAsync(server, "cover.jpg"));
        // The new entry has a logo too.
        var logo = replace ? (File.Exists(Path.Join(folder, "logo.png")) ? "logo.png" : "logo.jpg") : "logo.jpg";
        Assert.Equal(PictureOf(replace ? "logo2" : "logo"), await FileAsync(server, logo));
    }

    [Fact]
    public async Task Consent_to_replace_covers_only_the_pictures_that_were_there()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Alpha (2000)")).FullName;
        foreach (var name in new[] { "cover.jpg", "logo.jpg" })
            await File.WriteAllBytesAsync(Path.Join(folder, name), PictureOf("old " + name), Ct);
        var (admin, id) = await LoadedAsync(server);

        web.Failures["shared.akamai.steamstatic.com"] = HttpStatusCode.ServiceUnavailable;
        await ChooseAsync(admin, id, "steam:2", replace: true);
        Assert.Equal(PictureOf("old cover.jpg"), await FileAsync(server, "cover.jpg"));

        // Meanwhile the user puts in a banner of their own and another logo.
        File.Delete(Path.Join(folder, "banner.jpg"));
        await File.WriteAllBytesAsync(Path.Join(folder, "banner.png"), PictureOf("my banner"), Ct);
        await File.WriteAllBytesAsync(Path.Join(folder, "logo.jpg"), PictureOf("my logo"), Ct);

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        await ScanAsync(admin);
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);
        Assert.Equal(PictureOf("my banner"), await FileAsync(server, "banner.png"));
        Assert.Equal(PictureOf("my logo"), await FileAsync(server, "logo.jpg"));
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
    }

    [Fact]
    public async Task The_background_leaves_a_reserve_of_requests_to_Steam()
    {
        using var limit = new SteamLimit(permits: 5, window: TimeSpan.FromSeconds(1), reserve: 2);
        await limit.WaitForBackgroundAsync(Ct);
        for (var i = 0; i < 3; i++)
            await limit.WaitAsync(Ct);

        var background = limit.WaitForBackgroundAsync(Ct);
        // People get the reserve at once.
        var person = limit.WaitAsync(Ct);
        Assert.True(person.IsCompletedSuccessfully);
        Assert.False(background.IsCompleted);
        // Until requests are free again.
        await background.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [Fact]
    public async Task A_game_loaded_before_a_change_does_not_undo_it()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var early = (await db.Games.FindAsync([id], Ct))!;
        await ChooseAsync(admin, id, "steam:2");

        await server.Services.GetRequiredService<GameMedia>().UpdateAsync(db, early, ct: Ct);

        var page = await PageAsync(admin, id);
        Assert.Equal(("steam:2", "manual", "Studio 2"), (page.Match.Source, page.Match.State, page.Developer));
        var nfo = XDocument.Load(Path.Join(server.Games, "Alpha (2000)", "game.nfo")).Root!;
        Assert.Equal(("steam:2", "Studio 2"), ((string?)nfo.Element("source"), (string?)nfo.Element("developer")));
    }

    [Fact]
    public async Task No_entry_stops_every_search_also_with_a_new_database()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);

        var page = await ChooseAsync(admin, id, null, "none");
        Assert.Equal((null, "none"), (page.Match.Source, page.Match.State));
        Assert.Equal((null, null, null), (page.Cover, page.Description, page.Genre));
        Assert.Empty(page.Pictures);
        Assert.False(File.Exists(Path.Join(server.Games, "Alpha (2000)", "cover.jpg")));

        var web = Web();
        await using var second = new TestServer(web: web);
        Directory.Move(Path.Join(server.Games, "Alpha (2000)"), Path.Join(second.Games, "Alpha (2000)"));
        var (admin2, _) = await AddGameAsync(second, "Alpha (2000)");
        await ScanAsync(admin2);
        await Fetcher(second).FetchNextAsync(Ct);
        await TestServer.WaitForBackgroundAsync(admin2);
        Assert.Equal("none", (await PageAsync(admin2, id)).Match.State);
        Assert.Equal(0, web.Requests);
    }

    [Fact]
    public async Task A_choice_survives_a_new_database()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await ChooseAsync(admin, id, "steam:2");
        var nfo = XDocument.Load(Path.Join(server.Games, "Alpha (2000)", "game.nfo")).Root!.Element("source")!;
        Assert.Equal(("steam:2", "manual"), (nfo.Value, (string?)nfo.Attribute("match")));

        await using var second = new TestServer(web: Web());
        Directory.Move(Path.Join(server.Games, "Alpha (2000)"), Path.Join(second.Games, "Alpha (2000)"));
        var (admin2, _) = await AddGameAsync(second, "Alpha (2000)");
        await Fetcher(second).FetchNextAsync(Ct);
        var match = (await PageAsync(admin2, id)).Match;
        Assert.Equal(("steam:2", "manual"), (match.Source, match.State));
    }

    [Fact]
    public async Task A_source_changed_by_hand_is_a_choice()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var file = Path.Join(server.Games, "Alpha (2000)", "game.nfo");
        var nfo = XDocument.Load(file);
        nfo.Root!.Element("source")!.Value = "steam:2";
        nfo.Root.Element("genre")!.Value = "Mein Genre";
        nfo.Save(file);

        await ScanAsync(admin);
        await TestServer.WaitForBackgroundAsync(admin);
        var page = await LoadAsync(admin, id);
        Assert.Equal(("steam:2", "manual"), (page.Match.Source, page.Match.State));
        Assert.Equal(("Text 2 german.", "Mein Genre", "Studio 2"), (page.Description, page.Genre, page.Developer));
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg"));
    }

    [Fact]
    public async Task A_choice_counts_even_if_the_website_fails_meanwhile()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);

        web.Failures["store.steampowered.com"] = HttpStatusCode.ServiceUnavailable;
        var page = await ChooseAsync(admin, id, "steam:2");
        Assert.Equal(("steam:2", "manual", null), (page.Match.Source, page.Match.State, page.Description));

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.Equal("Text 2 german.", (await PageAsync(admin, id)).Description);
    }

    [Fact]
    public async Task A_sure_entry_from_before_loads_nothing_again()
    {
        var web = Web();
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await LoadedAsync(server);
        Assert.True(await Fetcher(server).WriteNextAsync(Ct));
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            (await db.Games.FindAsync([id], Ct))!.MatchState = null;
            await db.SaveChangesAsync(Ct);
        }
        var before = await PageAsync(admin, id);
        Assert.Equal(1, (await MatchesAsync(admin)).Pending);
        lock (web.Log)
            web.Log.Clear();

        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        var page = await PageAsync(admin, id);
        Assert.Equal("sure", page.Match.State);
        Assert.Equal((before.Description, before.DescriptionBy), (page.Description, page.DescriptionBy));
        Assert.False(Asked(web, "storesearch"));
        Assert.False(Asked(web, "shot1.jpg"));
    }

    [Fact]
    public async Task A_renamed_folder_is_looked_up_again()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);

        Directory.Move(Path.Join(server.Games, "Alpha (2000)"), Path.Join(server.Games, "Alpha (2020)"));
        await ScanAsync(admin);
        await TestServer.WaitForBackgroundAsync(admin);
        var page = await LoadAsync(admin, id);
        Assert.Equal(("steam:2", "sure", 2020), (page.Match.Source, page.Match.State, page.Year));
        Assert.Equal("Text 2 german.", page.Description);
        Assert.Equal(PictureOf("cover2"), await FileAsync(server, "cover.jpg", "Alpha (2020)"));
    }

    [Fact]
    public async Task A_text_for_the_old_entry_is_dropped()
    {
        var writer = new SlowWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await LoadedAsync(server);

        var writing = Fetcher(server).WriteNextAsync(Ct);
        await writer.Started.Task.WaitAsync(Ct);
        await ChooseAsync(admin, id, "steam:2");
        writer.Finish.SetResult();
        await writing;

        var page = await PageAsync(admin, id);
        Assert.Equal((null, "Text 2 german."), (page.DescriptionBy, page.Description));
    }

    [Theory]
    [InlineData("steam:2", "steam:2")]
    [InlineData("https://store.steampowered.com/app/2/Alpha/", "steam:2")]
    [InlineData("https://www.gog.com/de/game/alpha", "gog:7")]
    [InlineData("gog:7", "gog:7")]
    [InlineData("https://de.wikipedia.org/wiki/Alpha_(Spiel)", "steam:2")]
    [InlineData("https://www.wikidata.org/wiki/Q9", "wikidata:Q9")]
    [InlineData("https://example.org/app/2", null)]
    [InlineData("https://store.steampowered.com/app/99/", null)]
    public async Task Addresses_and_ids_name_an_entry(string query, string? source)
    {
        var web = Web();
        web["catalog.gog.com/v1/catalog"] = """{"products":[{"id":"7","title":"Alpha","slug":"alpha"}]}""";
        web["api.gog.com/products/7"] = """{"title":"Alpha","slug":"alpha","release_date":"2000-01-01"}""";
        web["www.wikidata.org/w/api.php?action=wbgetentities&sites=dewiki&titles=Alpha (Spiel)"] = """{"entities":{"Q8":{}}}""";
        web["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q8"] =
            """{"entities":{"Q8":{"claims":{"P1733":[{"mainsnak":{"datavalue":{"value":"2"}}}]}}}}""";
        web["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q9"] =
            """{"entities":{"Q9":{"labels":{"de":{"value":"Alpha"}}}}}""";
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);

        var found = (await admin.GetFromJsonAsync<CandidateSearch>(
            $"/api/games/{id}/match/search?query={Uri.EscapeDataString(query)}", Ct))!;
        // A game that a shop has comes with Wikipedia's entry after the shop's.
        string?[] expected = source is null ? [] : query.Contains("wikipedia.org") ? [source, "wikidata:Q8"] : [source];
        Assert.Equal(expected, found.Candidates.Select(c => c.Source));
        var tooLong = await admin.GetAsync($"/api/games/{id}/match/search?query={new string('a', 201)}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task Only_admins_may_match_and_only_known_entries_have_pictures()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        var (member, _) = await server.CreateMemberAsync(admin, "Anna");
        foreach (var address in new[] { "/api/manage/games", $"/api/games/{id}/match", $"/api/games/{id}/match/search?query=a" })
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(address, Ct)).StatusCode);
        // The search of the wish list shows these pictures to everyone signed in.
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync("/api/match/picture/steam:1", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync("/api/match/picture/steam:1", Ct)).StatusCode);
        var put = await member.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange("steam:2", "entry"), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal("steam:1", (await PageAsync(member, id)).Match.Source);

        foreach (var (source, mode) in new[] { ("steam:x", "entry"), ("steam:99", "entry"), ("steam:1", "sonst") })
        {
            var answer = await admin.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange(source, mode), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        }

        Assert.Equal(PictureOf("cover2"), await admin.GetByteArrayAsync("/api/match/picture/steam:2", Ct));
        foreach (var source in new[] { "steam:0", "steam:99", "gog:5", "wikidata:Q1", "steam:1%0A", "https:%2F%2Fexample.org" })
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/match/picture/{source}", Ct)).StatusCode);
    }

    private sealed class SlowWriter : IDescriptionWriter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsConfigured => true;

        public async Task<GameTexts?> WriteAsync(string title, string? edition, IReadOnlyList<SourceText> sources, CancellationToken ct)
        {
            Started.TrySetResult();
            await Finish.Task.WaitAsync(ct);
            return new GameTexts(new GameText("", "Alt.", [], ""), new GameText("", "Old.", [], ""), "Testmodell");
        }
    }
}

/// <summary>What the administration says about the matching.</summary>
/// <param name="Open">The games with an entry to check.</param>
/// <param name="Pending">Games nobody has looked up yet.</param>
internal record MatchList(List<MatchItem> Open, int Pending, string? Problem)
{
    public static MatchList Of(ManageList list) => new(
        [.. list.Games.Where(g => g.State == "match").Select(g => new MatchItem(
            g.Id, g.Title, g.Folder, g.Edition, g.Year, g.Cover, g.SuggestionSource, g.Suggestion))],
        list.Games.Count(g => g.State == "pending"), list.Problem);
}

internal record MatchItem(
    Guid Id, string Title, string Folder, string? Edition, int? Year, string? Cover, string? Source, string? Suggestion);
