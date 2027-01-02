using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>Wikipedia is no source anymore, Wikidata only helps to find the game.</summary>
public class WikipediaRemovalTests
{
    private const string Article = "wikipedia:de:Alpha";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Steam has "Alpha" of 2000. Wikidata may know another "Alpha" that no shop has.
    private static FakeWeb Web(int? rivalYear = null)
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"}]}""",
        };
        foreach (var language in new[] { "german", "english" })
            web[$"store.steampowered.com/api/appdetails?appids=1&l={language}"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["1"] = new { data = new { name = "Alpha", short_description = $"Text {language}.", release_date = new { date = "1. Okt. 2000" } } },
            });
        if (rivalYear is { } year)
        {
            web["www.wikidata.org/w/api.php?srsearch=Alpha haswbstatement:P31=Q7889"] = """{"query":{"search":[{"title":"Q5"}]}}""";
            web["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q5"] = """
                {"entities":{"Q5":{"labels":{"de":{"value":"Alpha"}},
                  "claims":{"P577":[{"mainsnak":{"datavalue":{"value":{"time":"+YEAR-01-01T00:00:00Z"}}}}]}}}}
                """.Replace("YEAR", $"{year}");
        }
        return web;
    }

    private static async Task<(HttpClient Admin, Guid Id)> LoadedAsync(TestServer server, string folder = "Alpha (2000)")
    {
        var (admin, id) = await AddGameAsync(server, folder);
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);
        return (admin, id);
    }

    // As an earlier version left the game behind.
    private static async Task ChangeAsync(TestServer server, Action<Game> change)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        change(await db.Games.SingleAsync(Ct));
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<Game> StoredAsync(TestServer server)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ArchieveDb>().Games.AsNoTracking().SingleAsync(Ct);
    }

    private static async Task CleanAndFetchAsync(TestServer server)
    {
        await Fetcher(server).RemoveWikipediaAsync(Ct);
        // Nothing is left to do after a few runs.
        var runs = 0;
        while (await Fetcher(server).FetchNextAsync(Ct))
            Assert.True(++runs < 5);
    }

    private static string Nfo(TestServer server) => File.ReadAllText(Path.Combine(server.Games, "Alpha (2000)", "game.nfo"));

    [Fact]
    public async Task Nothing_is_asked_of_Wikipedia()
    {
        var web = Web(rivalYear: 2000);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        await admin.GetAsync($"/api/games/{id}/match", Ct);
        await admin.GetAsync($"/api/games/{id}/match/search?query={Uri.EscapeDataString("https://de.wikipedia.org/wiki/Alpha")}", Ct);

        Assert.Contains(web.Log, r => r.Address.Host == "www.wikidata.org");
        Assert.DoesNotContain(web.Log, r => r.Address.Host.EndsWith("wikipedia.org", StringComparison.Ordinal));
        Assert.DoesNotContain(web.Log, r => r.Address.Query.Contains("sitelinks", StringComparison.Ordinal));
    }

    [Theory]
    // Nothing says which of the two it is.
    [InlineData("Alpha", 2020, "steam:1", "unsure")]
    [InlineData("Alpha (2001)", 2002, "steam:1", "unsure")]
    // The year rules the other one out.
    [InlineData("Alpha (2000)", 2020, "steam:1", "sure")]
    // The same game.
    [InlineData("Alpha (2000)", 2000, "steam:1", "sure")]
    public async Task A_game_that_only_Wikidata_knows_still_makes_a_shop_entry_unsure(
        string folder, int rivalYear, string source, string state)
    {
        await using var server = new TestServer(web: Web(rivalYear));
        var (admin, id) = await LoadedAsync(server, folder);

        var match = (await PageAsync(admin, id)).Match;
        Assert.Equal((source, state), (match.Source, match.State));
    }

    [Fact]
    public async Task A_game_that_no_shop_has_gets_no_entry()
    {
        var web = Web(rivalYear: 2000);
        web["store.steampowered.com/api/storesearch/"] = "{}";
        var writer = new FakeWriter();
        await using var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await LoadedAsync(server);

        var page = await PageAsync(admin, id);
        Assert.Equal((null, "unsure", null), (page.Match.Source, page.Match.State, page.Description));
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("sure")]
    [InlineData("unsure")]
    public async Task A_game_with_nothing_but_Wikidata_is_looked_up_again(string state)
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await ChangeAsync(server, g => (g.DetailsSource, g.MatchName, g.MatchState) = ("wikidata:Q5", "Alpha", state));

        await CleanAndFetchAsync(server);

        var page = await PageAsync(admin, id);
        Assert.Equal(("steam:1", "sure"), (page.Match.Source, page.Match.State));
        Assert.DoesNotContain("wikidata", Nfo(server));
    }

    [Fact]
    public async Task Other_entries_and_the_choice_stay()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await LoadedAsync(server);
        await ChangeAsync(server, g =>
        {
            (g.DetailsSource, g.MatchName, g.MatchState) = ("wikidata:Q5", "Alpha", "manual");
            g.MoreTexts = [new GameLink("steam:1", "Alpha", null)];
        });

        await CleanAndFetchAsync(server);

        var page = await PageAsync(admin, id);
        Assert.Equal(("steam:1", "manual", "Text german."), (page.Match.Source, page.Match.State, page.Description));
        Assert.Empty((await StoredAsync(server)).MoreTexts);
        Assert.DoesNotContain("wikidata", Nfo(server));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_text_taken_from_Wikipedia_is_loaded_again_or_goes(bool hasOther)
    {
        var web = Web();
        if (!hasOther)
        {
            foreach (var language in new[] { "german", "english" })
                web[$"store.steampowered.com/api/appdetails?appids=1&l={language}"] = """{"1":{"data":{"name":"Alpha","release_date":{"date":"1. Okt. 2000"}}}}""";
        }
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        await ChangeAsync(server, g => (g.Description, g.DescriptionSources) = ("Aus Wikipedia.", Article));
        await CleanAndFetchAsync(server);

        var page = await PageAsync(admin, id);
        Assert.Equal(
            hasOther ? ("Text german.", "steam:1") : ((string?)null, (string?)null), (page.Description, page.DescriptionSources));
        Assert.DoesNotContain("Aus Wikipedia.", Nfo(server));
    }

    [Fact]
    public async Task Texts_of_the_AI_and_of_admins_stay_and_are_not_written_again()
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var (admin, id) = await LoadedAsync(server);
        await ChangeAsync(server, g =>
        {
            (g.DetailsSource, g.MatchName, g.MatchState) = ("wikidata:Q5", "Alpha", "manual");
            (g.Description, g.DescriptionBy, g.DescriptionSources) = ("Von der KI.", "Testmodell", "steam:1 " + Article);
            g.OwnDescriptionEn = "Mine.";
            g.WriterCheckedAt = server.Clock.GetUtcNow().UtcDateTime;
        });

        await CleanAndFetchAsync(server);
        Assert.False(await Fetcher(server).WriteNextAsync(Ct));

        var page = await PageAsync(admin, id);
        Assert.Equal(("steam:1", "Von der KI.", "Testmodell", "steam:1 " + Article),
            (page.Match.Source, page.Description, page.DescriptionBy, page.DescriptionSources));
        Assert.Equal("Mine.", page.Descriptions.En.Text);
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData("""<source match="manual" written="wikidata:Q5 steam:1">wikidata:Q5</source><source>steam:1</source>""", "manual")]
    [InlineData("""<source match="manual" written="wikidata:Q5">wikidata:Q5</source>""", "sure")]
    public async Task A_game_nfo_with_Wikidata_is_read_without_it(string sources, string state)
    {
        var writer = new FakeWriter();
        await using var server = new TestServer(web: Web(), writer: writer);
        var folder = Directory.CreateDirectory(Path.Combine(server.Games, "Alpha (2000)")).FullName;
        // With the hash of the text, as Archieve writes found texts.
        await File.WriteAllTextAsync(Path.Combine(folder, "game.nfo"),
            $"<game>{sources}<description hash=\"de2b48013991\">Aus Wikipedia.</description><descriptionsources>{Article}</descriptionsources></game>", Ct);
        var (admin, id) = await LoadedAsync(server);

        await CleanAndFetchAsync(server);

        var page = await PageAsync(admin, id);
        Assert.Equal(("steam:1", state, "Text german."), (page.Match.Source, page.Match.State, page.Description));
        Assert.DoesNotContain("wikidata", Nfo(server));
        Assert.DoesNotContain("wikipedia", Nfo(server));
    }
}
