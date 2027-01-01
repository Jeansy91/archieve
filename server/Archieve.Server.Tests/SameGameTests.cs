using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>The writer only gets texts that are surely about the game.</summary>
public class SameGameTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Steam alone: what it calls the game and when, and what Wikidata says about its page.
    private static FakeWeb Web(string found, string steam, int steamYear, string[]? aliases = null, int[]? years = null)
    {
        var web = DescriptionTests.Web();
        web["catalog.gog.com/v1/catalog"] = "{}";
        web["store.steampowered.com/api/storesearch/"] = JsonSerializer.Serialize(new { items = new[] { new { id = 400, name = found } } });
        foreach (var (language, text) in new[] { ("german", "Rätsel mit Portalen."), ("english", "Puzzles with portals.") })
            web[$"store.steampowered.com/api/appdetails?l={language}"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["400"] = new { data = new { name = steam, short_description = text, release_date = new { date = $"1. Okt. {steamYear}" } } },
            });
        web["www.wikidata.org/w/api.php?action=wbgetentities&ids=Q1"] = JsonSerializer.Serialize(new
        {
            entities = new
            {
                Q1 = new
                {
                    aliases = new { de = (aliases ?? []).Select(value => new { value }) },
                    claims = new
                    {
                        P577 = (years ?? []).Select(year => new { mainsnak = new { datavalue = new { value = new { time = $"+{year}-01-01T00:00:00Z" } } } }),
                    },
                    sitelinks = new { dewiki = new { title = "Portal (Computerspiel)" } },
                },
            },
        });
        return web;
    }

    private static async Task<(TestServer Server, HttpClient Admin, Guid Id, FakeWriter Writer)> StartAsync(FakeWeb web, string folder)
    {
        var writer = new FakeWriter();
        var server = new TestServer(web: web, writer: writer);
        var (admin, id) = await AddGameAsync(server, folder);
        await LoadAsync(admin, id);
        return (server, admin, id, writer);
    }

    private static async Task<bool> WriteAsync(TestServer server) =>
        await Fetcher(server).WriteNextAsync(Ct) || await Fetcher(server).WriteNextAsync(Ct);

    private static async Task<List<(Guid, string)>> UnsureAsync(HttpClient admin) =>
        [.. (await admin.GetFromJsonAsync<MatchList>("/api/matches", Ct))!.Open.Select(m => (m.Id, m.Title))];

    [Theory]
    // A German title that only Wikidata knows.
    [InlineData("Die Gilde 2", "Die Gilde 2", "The Guild II", 2006, "Die Gilde 2", new[] { 2006 }, true)]
    // A remake.
    [InlineData("Portal (1998)", "Portal", "Portal", 2019, null, new[] { 2019 }, false)]
    // An old game with the year of its release on Steam.
    [InlineData("Portal (1998)", "Portal", "Portal", 2019, null, new[] { 2019, 1998 }, true)]
    [InlineData("Empire Earth", "Empire Earth: The Art of Conquest", "Empire Earth: The Art of Conquest", 2001, null, new[] { 2001 }, false)]
    [InlineData("Portal", "Portal", "Portal - Game of the Year Edition", 2007, null, new int[0], true)]
    [InlineData("Portal", "Portal Remastered", "Portal Remastered", 2007, null, new int[0], false)]
    public async Task Only_sure_texts_are_written_from(
        string folder, string found, string steam, int steamYear, string? alias, int[] years, bool used)
    {
        var (server, admin, id, writer) = await StartAsync(Web(found, steam, steamYear, alias is null ? [] : [alias], years), folder);
        await using var _ = server;
        var shown = (await PageAsync(admin, id)).Description;
        Assert.Equal(used ? 0 : 1, (await UnsureAsync(admin)).Count);

        Assert.Equal(used, await WriteAsync(server));
        Assert.Equal(used, writer.Calls.Count == 1);
        var page = await PageAsync(admin, id);
        if (used)
        {
            Assert.Contains(writer.Calls[0].Sources, s => s.Source == "steam:400");
            Assert.Contains(writer.Calls[0].Sources, s => s.Source.StartsWith("wikipedia:de:", StringComparison.Ordinal));
            Assert.Empty(await UnsureAsync(admin));
        }
        else
        {
            // What is shown stays.
            Assert.Equal((shown, null), (page.Description, page.DescriptionBy));
            Assert.Equal([(id, page.Title)], await UnsureAsync(admin));
            Assert.Equal(1, (await admin.GetFromJsonAsync<AiInfo>("/api/ai", Ct))!.UnsureCount);
        }
    }

    [Fact]
    public async Task An_admin_can_say_that_the_found_text_is_the_right_one()
    {
        var web = Web("Portal", "Portal", 2019, years: [2019]);
        // GOG has the original, which does not fit to what the admin has seen.
        web["catalog.gog.com/v1/catalog"] = """{"products":[{"id":"9","title":"Portal","releaseDate":"1998-01-01"}]}""";
        web["api.gog.com/products/9?locale=de-DE"] =
            """{"title":"Portal","release_date":"1998-01-01","description":{"full":"<p>Der Text von GOG.</p>"}}""";
        var (server, admin, id, writer) = await StartAsync(web, "Portal (2005)");
        await using var _ = server;
        Assert.False(await WriteAsync(server));
        // GOG's game is another one than the guess, so its text is not shown either.
        Assert.DoesNotContain("gog:9", (await PageAsync(admin, id)).DescriptionSources);

        (await admin.PostAsync($"/api/games/{id}/description/rewrite", null, Ct)).EnsureSuccessStatusCode();
        Assert.True(await WriteAsync(server));
        var sources = Assert.Single(writer.Calls).Sources.Select(s => s.Source).Distinct().ToList();
        Assert.Contains("steam:400", sources);
        Assert.Contains("wikipedia:de:Portal_(Computerspiel)", sources);
        Assert.DoesNotContain("gog:9", sources);
        // Only what the AI got is named.
        Assert.Equal(string.Join(' ', sources), (await PageAsync(admin, id)).DescriptionSources);
        Assert.Empty(await UnsureAsync(admin));
    }

    [Fact]
    public async Task Without_Wikidata_the_game_is_tried_again()
    {
        var web = Web("The Guild II", "The Guild II", 2006, ["Die Gilde 2"]);
        web.Failures["www.wikidata.org"] = HttpStatusCode.ServiceUnavailable;
        var (server, admin, id, writer) = await StartAsync(web, "Die Gilde 2");
        await using var disposed = server;

        server.Clock.Advance(SourcePauses.Length);
        Assert.Null((await PageAsync(admin, id)).Match.State);
        Assert.False(await WriteAsync(server));
        Assert.Empty(writer.Calls);
        Assert.Empty(await UnsureAsync(admin));

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.True(await WriteAsync(server));
        Assert.Single(writer.Calls);
    }

    [Theory]
    [InlineData("Gothic", "Gothic Gold Edition", true)]
    [InlineData("Gothic Complete", "Gothic", true)]
    [InlineData("Anno 1602", "Anno 1602 - 20th Anniversary Edition", true)]
    [InlineData("Die Gilde II", "Die Gilde 2", true)]
    [InlineData("BioShock", "BioShock (Video Game)", true)]
    [InlineData("BioShock", "BioShock™ Remastered", false)]
    [InlineData("BioShock", "BioShock (Remastered)", false)]
    [InlineData("BioShock Remastered", "BioShock Remastered Edition", true)]
    [InlineData("Doom", "Doom HD", false)]
    [InlineData("Metro", "Metro Redux", false)]
    [InlineData("Empire Earth", "Empire Earth: The Art of Conquest", false)]
    [InlineData("Gold", "Gold", true)]
    public void Editions_are_the_same_game_other_versions_are_not(string title, string name, bool same) =>
        Assert.Equal(same, TitleMatch.IsSame(title, name));

    [Theory]
    [InlineData("Age of Empires - Definitive Edition", "Endless Space - Definitive Edition", false)]
    [InlineData("Age of Empires", "Age of Wonders", true)]
    [InlineData("Witch", "The Witcher 3", true)]
    [InlineData("Age", "Agent Alpha", false)]
    public void Names_share_a_word_that_tells_the_game(string title, string name, bool shares) =>
        Assert.Equal(shares, TitleMatch.HasAny(TitleMatch.KeyWords(title), name));
}
