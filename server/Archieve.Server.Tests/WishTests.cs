using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>Games that users miss.</summary>
public class WishTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    // Steam has "Alpha" of 2000 and its remake of 2020, GOG has the one of 2000.
    private static FakeWeb Web()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"},{"id":2,"name":"Alpha"}]}""",
        };
        Add(web, 1, "Alpha", 2000, """
            "price_overview":{"currency":"EUR","initial":1999,"final":999}
            """);
        Add(web, 2, "Alpha", 2020, "\"is_free\":true");
        AddGog(web, "9.99");
        return web;
    }

    private static void Add(FakeWeb web, int id, string name, int year, string more = "\"is_free\":false")
    {
        var page = new Dictionary<string, object>
        {
            [$"{id}"] = new
            {
                success = true,
                data = JsonSerializer.Deserialize<JsonElement>(
                    $$"""{"name":"{{name}}","release_date":{"date":"1. Okt. {{year}}"},{{more}}}"""),
            },
        };
        foreach (var language in new[] { "german", "english" })
            web[$"store.steampowered.com/api/appdetails?appids={id}&l={language}"] = JsonSerializer.Serialize(page);
        web[$"shared.akamai.steamstatic.com/store_item_assets/steam/apps/{id}/library_600x900.jpg"] = $"bild:cover{id}";
    }

    private static void AddGog(FakeWeb web, string amount)
    {
        web["catalog.gog.com/v1/catalog"] = """
            {"products":[{"id":"7","title":"Alpha","slug":"alpha","releaseDate":"2000.01.01",
              "coverVertical":"https://images.gog-statics.com/alpha.jpg",
              "price":{"finalMoney":{"amount":"AMOUNT","currency":"EUR"}}}]}
            """.Replace("AMOUNT", amount);
        web["api.gog.com/products/7"] = """{"title":"Alpha","slug":"alpha"}""";
        web["images.gog-statics.com/alpha.jpg"] = "bild:gog";
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string? source) =>
        client.PostAsJsonAsync("/api/wishes", new WishRequest(source), Ct);

    private static async Task<WishInfo> WishAsync(HttpClient client, string source) =>
        await InfoAsync(await PostAsync(client, source));

    private static async Task<WishInfo> InfoAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WishInfo>(Ct))!;
    }

    private static async Task<List<WishInfo>> WishesAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<List<WishInfo>>("/api/wishes", Ct))!;

    private static async Task<WishSearch> SearchAsync(HttpClient client, string query = "Alpha") =>
        (await client.GetFromJsonAsync<WishSearch>($"/api/wishes/search?query={Uri.EscapeDataString(query)}", Ct))!;

    private static async Task<WishNews> NewsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<WishNews>("/api/wishes/news", Ct))!;

    private static Task<HttpResponseMessage> PutAsync(
        HttpClient client, Guid id, string state, string? reason = null, Guid? game = null) =>
        client.PutAsJsonAsync($"/api/wishes/{id}", new WishChange(state, reason, game), Ct);

    private static async Task<WishInfo> ChangeAsync(
        HttpClient client, Guid id, string state, string? reason = null, Guid? game = null) =>
        await InfoAsync(await PutAsync(client, id, state, reason, game));

    private static async Task<WishInfo> NotGameAsync(HttpClient client, Guid id, Guid game) =>
        await InfoAsync(await client.PutAsJsonAsync($"/api/wishes/{id}/not-game", new NotGame(game), Ct));

    private static async Task<string?> DetailAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString();
    }

    private static async Task RescanAsync(HttpClient admin)
    {
        await ScanAsync(admin);
        await TestServer.WaitForBackgroundAsync(admin);
    }

    /// <summary>Scans a game that has everything to be ready once it is assigned.</summary>
    private static async Task<Guid> ScanFolderAsync(TestServer server, HttpClient admin, string folder)
    {
        Directory.CreateDirectory(Path.Combine(server.Games, folder));
        await File.WriteAllBytesAsync(Path.Combine(server.Games, folder, "v1.0.zip"), [], Ct);
        await RescanAsync(admin);
        var id = (await TestServer.AllGamesAsync(admin)).Games.Single().Id;
        await TestServer.ReleaseAsync(admin, id);
        return id;
    }

    private static async Task PricesAsync(HttpClient admin) =>
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/wishes/prices", null, Ct)).StatusCode);

    [Fact]
    public async Task Everyone_signed_in_may_wish_and_only_admins_decide()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Anna");
        var wish = await WishAsync(member, "steam:1");

        var signedOut = server.CreateClient();
        foreach (var address in new[] { "/api/wishes", "/api/wishes/search?query=a", "/api/wishes/news", wish.Cover, "/api/match/picture/steam:1" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.GetAsync(address, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(signedOut, "steam:1")).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(member, wish.Id, "accepted")).StatusCode);
        var notGame = await member.PutAsJsonAsync($"/api/wishes/{wish.Id}/not-game", new NotGame(Guid.NewGuid()), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, notGame.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.DeleteAsync($"/api/wishes/{wish.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync("/api/wishes/prices", null, Ct)).StatusCode);

        var own = Assert.Single(await WishesAsync(member));
        Assert.Equal((null, null, null), (own.Users, own.Price, own.Suggestion));
        var seen = Assert.Single(await WishesAsync(admin));
        Assert.Equal(["Anna"], seen.Users!);
        Assert.Equal((999, "EUR"), (seen.Price!.Cents, seen.Price.Currency));
        Assert.Equal(new WishNews(0, 1), await NewsAsync(admin));
        Assert.Equal(new WishNews(0, 0), await NewsAsync(member));
    }

    [Fact]
    public async Task The_search_says_what_is_there_already()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var game = await ScanFolderAsync(server, admin, "Alpha (2000)");

        var result = await SearchAsync(admin);
        Assert.Null(result.Problem);
        Assert.Equal(["gog:7", "steam:1", "steam:2"], result.Hits.Select(h => h.Source).Order(StringComparer.Ordinal));
        var first = result.Hits.Single(h => h.Source == "steam:1");
        Assert.Equal(("Steam", "Alpha", 2000, "yes", "/api/match/picture/steam:1"),
            (first.Shop, first.Title, first.Year, first.InLibrary, first.Picture));
        Assert.Equal(game, first.Game!.Id);
        Assert.Null(result.Hits.Single(h => h.Source == "steam:2").InLibrary);

        await WishAsync(admin, "steam:2");
        var address = Assert.Single((await SearchAsync(admin, "https://store.steampowered.com/app/2/Alpha/")).Hits);
        Assert.Equal(("steam:2", "open", 1, true), (address.Source, address.Wish!.State, address.Wish.Count, address.Wish.IsMine));

        foreach (var query in new[] { "", new string('a', 201) })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/wishes/search?query={query}", Ct)).StatusCode);
        var (member, _) = await server.CreateMemberAsync(admin, "Anna");
        Assert.Equal(PictureOf("cover2"), await member.GetByteArrayAsync("/api/match/picture/steam:2", Ct));
    }

    [Fact]
    public async Task The_same_game_is_one_wish_in_both_shops()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");

        var wish = await WishAsync(anna, "steam:1");
        Assert.Equal(("steam:1", "Alpha", 2000, "Steam", "open", 1, true),
            (wish.Source, wish.Title, wish.Year, wish.Shop, wish.State, wish.Count, wish.IsMine));
        Assert.Equal($"/api/wishes/{wish.Id}/cover", wish.Cover);
        Assert.Equal(1, (await WishAsync(anna, "steam:1")).Count);

        var joined = await WishAsync(admin, "gog:7");
        Assert.Equal((wish.Id, 2), (joined.Id, joined.Count));
        Assert.Equal(2, (await WishAsync(admin, "gog:7")).Count);
        // The remake is another game.
        Assert.NotEqual(wish.Id, (await WishAsync(admin, "steam:2")).Id);

        Assert.Equal(HttpStatusCode.NoContent, (await anna.DeleteAsync($"/api/wishes/{wish.Id}/mine", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anna.DeleteAsync($"/api/wishes/{wish.Id}/mine", Ct)).StatusCode);
        Assert.Equal(1, (await WishesAsync(admin)).Single(w => w.Id == wish.Id).Count);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/wishes/{wish.Id}/mine", Ct)).StatusCode);
        Assert.DoesNotContain(await WishesAsync(admin), w => w.Id == wish.Id);
        Assert.Equal("Diesen Wunsch gibt es nicht mehr.",
            await DetailAsync(await admin.DeleteAsync($"/api/wishes/{wish.Id}/mine", Ct), HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task A_listed_wish_can_be_joined_while_the_shop_is_down()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        await WishAsync(admin, "steam:1");

        web.Failures["store.steampowered.com"] = HttpStatusCode.ServiceUnavailable;
        var listed = Assert.Single(await WishesAsync(anna));
        var requests = web.Requests;
        Assert.Equal(2, (await WishAsync(anna, listed.Source)).Count);
        Assert.Equal(requests, web.Requests);

        Assert.Equal("Steam antwortet gerade nicht. Versuche es später noch einmal.",
            await DetailAsync(await PostAsync(anna, "steam:2"), HttpStatusCode.Conflict));
        Assert.NotNull((await SearchAsync(anna)).Problem);
    }

    [Fact]
    public async Task Only_entries_of_the_shops_that_exist_can_be_wished()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();

        foreach (var source in new[] { null, "wikidata:Q1", "steam:99", "gog:99", "steam:x" })
            Assert.Equal("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche.",
                await DetailAsync(await PostAsync(admin, source), HttpStatusCode.BadRequest));
        static StringContent Nothing() => new("null", Encoding.UTF8, "application/json");
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/wishes", Nothing(), Ct)).StatusCode);
        foreach (var address in new[] { $"/api/wishes/{id}", $"/api/wishes/{id}/not-game" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync(address, Nothing(), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(admin, id, "accepted")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/wishes/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/wishes/{id}/cover", Ct)).StatusCode);
    }

    [Fact]
    public async Task Nobody_has_more_than_50_open_wishes()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var user = db.Users.Single().Id;
            for (var i = 0; i < 50; i++)
            {
                var wish = new Wish { Source = $"steam:{100 + i}", Title = $"Spiel {i}", Address = "" };
                wish.Users.Add(new WishUser { WishId = wish.Id, UserId = user });
                db.Wishes.Add(wish);
            }
            await db.SaveChangesAsync(Ct);
        }

        Assert.StartsWith("Du hast schon 50 offene Wünsche.",
            await DetailAsync(await PostAsync(admin, "steam:1"), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_decision_is_news_and_a_declined_wish_stays_declined()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        var (ben, _) = await server.CreateMemberAsync(admin, "Ben");
        var wish = await WishAsync(anna, "steam:1");
        await WishAsync(admin, "steam:1");

        foreach (var reason in new[] { new string('a', 301), "zwei\nZeilen" })
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, wish.Id, "declined", reason)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, wish.Id, "weg")).StatusCode);
        var declined = await ChangeAsync(admin, wish.Id, "declined", "  Zu teuer.  ");
        // The admin who decided knows it.
        Assert.Equal(("declined", "Zu teuer.", false), (declined.State, declined.Reason, declined.IsNew));
        Assert.Equal(1, (await NewsAsync(anna)).News);
        Assert.True(Assert.Single(await WishesAsync(anna)).IsNew);
        Assert.Empty(await WishesAsync(ben));

        Assert.Equal(HttpStatusCode.NoContent, (await anna.PostAsync("/api/wishes/seen", null, Ct)).StatusCode);
        Assert.Equal(0, (await NewsAsync(anna)).News);
        // The same decision again is no news.
        await ChangeAsync(admin, wish.Id, "declined", "Zu teuer.");
        Assert.Equal(0, (await NewsAsync(anna)).News);

        Assert.Equal("Dieser Wunsch wurde abgelehnt. Begründung: Zu teuer.",
            await DetailAsync(await PostAsync(ben, "gog:7"), HttpStatusCode.Conflict));
        var hit = (await SearchAsync(ben)).Hits.Single(h => h.Source == "steam:1");
        Assert.Equal(("declined", "Zu teuer.", false), (hit.Wish!.State, hit.Wish.Reason, hit.Wish.IsMine));

        // It stays when nobody wishes it any more.
        await anna.DeleteAsync($"/api/wishes/{wish.Id}/mine", Ct);
        await admin.DeleteAsync($"/api/wishes/{wish.Id}/mine", Ct);
        Assert.Equal(0, Assert.Single(await WishesAsync(admin)).Count);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ben, "steam:1")).StatusCode);

        var open = await ChangeAsync(admin, wish.Id, "open");
        Assert.Equal(("open", null), (open.State, open.Reason));
        Assert.Equal(1, (await WishAsync(ben, "steam:1")).Count);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/wishes/{wish.Id}", Ct)).StatusCode);
        Assert.Empty(await WishesAsync(admin));
    }

    [Fact]
    public async Task A_scan_ticks_off_the_wish_and_a_game_that_is_gone_can_be_wished_again()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        var wish = await WishAsync(anna, "steam:1");
        var remake = await WishAsync(anna, "steam:2");

        var game = await ScanFolderAsync(server, admin, "Alpha (2000)");

        var wishes = await WishesAsync(anna);
        var done = wishes.Single(w => w.Id == wish.Id);
        Assert.Equal(("done", true, game), (done.State, done.IsNew, done.Game!.Id));
        Assert.Equal(1, (await NewsAsync(anna)).News);
        // The remake of another year is still missing.
        var open = wishes.Single(w => w.Id == remake.Id);
        Assert.Equal(("open", null), (open.State, open.Game));
        Assert.Null((await WishesAsync(admin)).Single(w => w.Id == remake.Id).Suggestion);
        Assert.Equal("„Alpha“ ist schon in der Bibliothek.",
            await DetailAsync(await PostAsync(admin, "gog:7"), HttpStatusCode.Conflict));

        Directory.Delete(Path.Combine(server.Games, "Alpha (2000)"), recursive: true);
        await RescanAsync(admin);
        Assert.Null((await WishesAsync(anna)).Single(w => w.Id == wish.Id).Game);
        Assert.Null((await SearchAsync(admin)).Hits.Single(h => h.Source == "steam:1").Wish);
        var again = await WishAsync(admin, "steam:1");
        Assert.NotEqual(wish.Id, again.Id);
        Assert.DoesNotContain(await WishesAsync(admin), w => w.Id == wish.Id);

        // The game may have another name, so no game is needed.
        await ChangeAsync(admin, again.Id, "done");
        Assert.Equal("Dieser Wunsch ist schon erfüllt.",
            await DetailAsync(await PostAsync(anna, "steam:1"), HttpStatusCode.Conflict));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("accepted")]
    public async Task A_reopened_wish_is_not_ticked_off_by_the_same_game_again(string state)
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var id = (await WishAsync(admin, "steam:1")).Id;
        var game = await ScanFolderAsync(server, admin, "Alpha (2000)");
        Assert.Equal("done", Assert.Single(await WishesAsync(admin)).State);

        Assert.Equal(state, (await ChangeAsync(admin, id, state)).State);
        await RescanAsync(admin);
        var wish = Assert.Single(await WishesAsync(admin));
        Assert.Equal((state, null, null), (wish.State, wish.Game, wish.Suggestion));

        // Confirming the game takes that back.
        await ChangeAsync(admin, id, "done", game: game);
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        Assert.Empty(db.Wishes.Single().NotGames);
    }

    [Fact]
    public async Task A_doubtful_game_is_suggested_until_an_admin_rules_it_out()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        var id = (await WishAsync(anna, "steam:1")).Id;
        var game = await ScanFolderAsync(server, admin, "Alpha");

        var wish = Assert.Single(await WishesAsync(admin));
        Assert.Equal(("open", game), (wish.State, wish.Suggestion!.Id));
        Assert.Equal("maybe", (await SearchAsync(anna)).Hits.Single(h => h.Source == "steam:1").InLibrary);
        Assert.Equal(1, (await NewsAsync(admin)).Waiting);

        Assert.Null((await NotGameAsync(admin, id, game)).Suggestion);
        await RescanAsync(admin);
        Assert.Null(Assert.Single(await WishesAsync(admin)).Suggestion);

        // Confirmed by hand after all.
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, id, "done", game: Guid.NewGuid())).StatusCode);
        var done = await ChangeAsync(admin, id, "done", game: game);
        Assert.Equal(("done", game, null), (done.State, done.Game!.Id, done.Suggestion));
        Assert.Equal(1, (await NewsAsync(anna)).News);

        // And taken back again.
        Assert.Equal("open", (await NotGameAsync(admin, id, game)).State);
        Assert.Equal(0, (await NewsAsync(anna)).News);
    }

    [Fact]
    public async Task A_match_chosen_later_ticks_off_the_wish()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        await WishAsync(anna, "steam:2");
        var game = await ScanFolderAsync(server, admin, "Alpha");
        Assert.Equal("open", Assert.Single(await WishesAsync(anna)).State);

        var chosen = await admin.PutAsJsonAsync($"/api/games/{game}/match", new MatchChange("steam:2", "entry"), Ct);
        chosen.EnsureSuccessStatusCode();

        var wish = Assert.Single(await WishesAsync(anna));
        Assert.Equal(("done", true, game), (wish.State, wish.IsNew, wish.Game!.Id));
    }

    [Fact]
    public async Task Prices_are_loaded_again_after_a_day_and_stay_if_the_shop_does_not_answer()
    {
        var web = Web();
        Add(web, 3, "Beta", 2001);
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        foreach (var source in new[] { "steam:1", "steam:2", "steam:3" })
            await WishAsync(admin, source);
        async Task<List<WishPrice>> LoadedAsync() =>
            [.. (await WishesAsync(admin)).OrderBy(w => w.Source, StringComparer.Ordinal).Select(w => w.Price!)];
        async Task<long?[]> CentsAsync() => [.. (await LoadedAsync()).Select(p => p.Cents)];
        Assert.Equal([999, 0, null], await CentsAsync());

        web["store.steampowered.com/api/appdetails?filters=price_overview&cc=DE"] = """
            {"1":{"success":true,"data":{"price_overview":{"currency":"EUR","final":499}}},
             "2":{"success":true,"data":[]},"3":{"success":true,"data":[]}}
            """;
        await PricesAsync(admin);
        Assert.Equal([999, 0, null], await CentsAsync());

        server.Clock.Advance(TimeSpan.FromHours(25));
        await PricesAsync(admin);
        Assert.Equal([499, 0, null], await CentsAsync());
        var before = await LoadedAsync();

        web.Failures["store.steampowered.com"] = HttpStatusCode.ServiceUnavailable;
        server.Clock.Advance(TimeSpan.FromHours(25));
        await PricesAsync(admin);
        Assert.Equal(before, await LoadedAsync());
    }

    [Theory]
    [InlineData("9.99", 999L)]
    [InlineData("0.00", 0L)]
    [InlineData("9,99", null)]
    [InlineData("teuer", null)]
    public async Task The_price_of_GOG_comes_from_its_catalogue(string amount, long? cents)
    {
        var web = Web();
        AddGog(web, amount);
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();

        var wish = await WishAsync(admin, "gog:7");
        Assert.Equal(("GOG", 2000, cents), (wish.Shop, wish.Year, wish.Price!.Cents));
        Assert.Equal(PictureOf("gog"), await admin.GetByteArrayAsync(wish.Cover, Ct));

        AddGog(web, "4.99");
        server.Clock.Advance(TimeSpan.FromHours(25));
        await PricesAsync(admin);
        Assert.Equal(499, Assert.Single(await WishesAsync(admin)).Price!.Cents);
    }

    [Fact]
    public async Task The_cover_is_loaded_once_and_goes_with_the_wish()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        var wish = await WishAsync(admin, "steam:1");

        var response = await admin.GetAsync(wish.Cover, Ct);
        Assert.Equal(PictureOf("cover1"), await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.True(response.Headers.CacheControl!.Private);
        web.Failures["shared.akamai.steamstatic.com"] = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(PictureOf("cover1"), await admin.GetByteArrayAsync(wish.Cover, Ct));
        var other = await WishAsync(admin, "steam:2");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(other.Cover, Ct)).StatusCode);

        var file = Path.Combine(server.Data, "covers", $"{wish.Id}");
        Assert.True(File.Exists(file));
        await admin.DeleteAsync($"/api/wishes/{wish.Id}", Ct);
        Assert.False(File.Exists(file));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(wish.Cover, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_deleted_user_takes_their_wishes_along()
    {
        await using var server = new TestServer(web: Web());
        var admin = await server.CreateAdminAsync();
        var (anna, user) = await server.CreateMemberAsync(admin, "Anna");
        await WishAsync(anna, "steam:1");
        var shared = await WishAsync(anna, "steam:2");
        await WishAsync(admin, "steam:2");

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{user.Id}", Ct)).StatusCode);

        var wish = Assert.Single(await WishesAsync(admin));
        Assert.Equal((shared.Id, 1), (wish.Id, wish.Count));
    }
}
