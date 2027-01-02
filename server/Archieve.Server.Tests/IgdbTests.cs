using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Archieve.Server.Tests.DescriptionTests;

namespace Archieve.Server.Tests;

/// <summary>IGDB as one more source, which needs an access.</summary>
public class IgdbTests
{
    private const string ClientId = "kennung123";
    private const string Secret = "geheim456";
    private const string SteamHost = "shared.akamai.steamstatic.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    private sealed record Request(Uri Address, string? ClientId, string? Authorization, string Body);

    /// <summary>Twitch and IGDB. What they know and how they answer may be changed while the test runs.</summary>
    private sealed class FakeIgdb
    {
        private int _tokens;

        public List<Request> Requests { get; } = [];
        public List<object> Games { get; } = [];
        public HttpStatusCode TwitchStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ApiStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>The API refuses the tokens up to this number.</summary>
        public int Expired { get; set; }

        public IEnumerable<Request> Queries => All().Where(r => r.Address.Host == "api.igdb.com");
        public int Tokens => _tokens;

        public List<Request> All()
        {
            lock (Requests)
                return [.. Requests];
        }

        public FakeIgdb(FakeWeb web)
        {
            web.Services["id.twitch.tv"] = (request, body, _) =>
            {
                Note(request, body);
                return Task.FromResult(TwitchStatus != HttpStatusCode.OK
                    ? Status(TwitchStatus)
                    : Json(new { access_token = $"token{Interlocked.Increment(ref _tokens)}", expires_in = 5_000_000, token_type = "bearer" }));
            };
            web.Services["api.igdb.com"] = (request, body, _) =>
            {
                Note(request, body);
                if (ApiStatus != HttpStatusCode.OK)
                    return Task.FromResult(Status(ApiStatus));
                if (int.Parse(request.Headers.Authorization!.Parameter![5..]) <= Expired)
                    return Task.FromResult(Status(HttpStatusCode.Unauthorized));
                var found = Games.Select(g => JsonSerializer.SerializeToElement(g)).Where(g =>
                    body.StartsWith("search \"", StringComparison.Ordinal) ? Matches(g, body.Split('"')[1])
                    : body.Contains("where id = ", StringComparison.Ordinal)
                        ? body.EndsWith($"where id = {g.GetProperty("id")};", StringComparison.Ordinal)
                    : body.Contains($"where slug = \"{g.GetProperty("slug")}\";", StringComparison.Ordinal));
                return Task.FromResult(Json(found.ToList()));
            };

            static bool Matches(JsonElement game, string term) =>
                term.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(word => game.GetRawText().Contains(word, StringComparison.OrdinalIgnoreCase));
        }

        private void Note(HttpRequestMessage request, string body)
        {
            lock (Requests)
                Requests.Add(new(request.RequestUri!,
                    request.Headers.TryGetValues("Client-ID", out var id) ? id.Single() : null,
                    request.Headers.Authorization?.ToString(), body));
        }

        private static HttpResponseMessage Status(HttpStatusCode status) => new(status);

        private static HttpResponseMessage Json(object body) =>
            new() { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private static long Seconds(int year) => new DateTimeOffset(year, 6, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private static object Game(
        int id, string name, int? year, string[]? otherNames = null, int[]? steam = null, int? version = null, int type = 0) => new
    {
        id,
        name,
        slug = $"spiel-{id}",
        url = $"https://www.igdb.com/games/spiel-{id}",
        summary = $"Zusammenfassung <{id}>.",
        storyline = $"Handlung {id}.",
        first_release_date = year is { } y ? Seconds(y) : (long?)null,
        game_type = type,
        version_parent = version,
        alternative_names = (otherNames ?? []).Append("start.exe").Select(n => new { name = n }),
        genres = new[] { new { name = "Indie" }, new { name = "Role-playing (RPG)" } },
        involved_companies = new[]
        {
            new { developer = false, company = new { name = "Verlag" } }, new { developer = true, company = new { name = $"Werkstatt {id}" } },
        },
        external_games = (steam ?? []).Select(app => new { external_game_source = 1, uid = $"{app}" }),
        cover = new { image_id = $"co{id}" },
        artworks = new object[]
        {
            new { image_id = $"logoart{id}", width = 1920, height = 1080, image_type = new { name = "Key art with logo" } },
            new { image_id = $"small{id}", width = 600, height = 800, image_type = new { name = "Artwork" } },
            new { image_id = $"art{id}", width = 1920, height = 1080, image_type = new { name = "Artwork" } },
            new { image_id = $"key{id}", width = 1920, height = 620, image_type = new { name = "key_art_without_logo" } },
            new { image_id = $"white{id}", width = 800, height = 300, image_type = new { name = "Game logo (white)" } },
            new { image_id = $"color{id}", width = 800, height = 300, image_type = new { name = "Game logo (color)" } },
            new { image_id = "../boese", width = 1920, height = 1080, image_type = new { name = "Artwork" } },
        },
        screenshots = new[] { new { image_id = $"shot{id}" } },
    };

    private static void AddPictures(FakeWeb web, int id)
    {
        const string path = "images.igdb.com/igdb/image/upload";
        foreach (var (size, name) in new[]
        {
            ("cover_big_2x", "co"), ("cover_big", "co"), ("1080p", "key"), ("720p", "key"), ("1080p", "art"), ("720p", "art"),
            ("1080p", "shot"), ("screenshot_med_2x", "shot"),
        })
            web[$"{path}/t_{size}/{name}{id}.jpg"] = $"bild:{size}-{name}{id}";
        web[$"{path}/t_720p/color{id}.png"] = $"bild:logo{id}";
    }

    private static void AddSteam(FakeWeb web, int id, string name, int year)
    {
        foreach (var language in new[] { "german", "english" })
            web[$"store.steampowered.com/api/appdetails?appids={id}&l={language}"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [$"{id}"] = new { data = new { name, short_description = $"Text {id} {language}.", release_date = new { date = $"1. Okt. {year}" } } },
            });
        web[$"{SteamHost}/store_item_assets/steam/apps/{id}/library_600x900.jpg"] = $"bild:cover{id}";
    }

    private static async Task<HttpResponseMessage> SaveAsync(HttpClient client, string? clientId = ClientId, string? secret = Secret) =>
        await client.PutAsJsonAsync("/api/igdb", new IgdbChange(clientId, secret), Ct);

    private static async Task<IgdbInfo> ConnectAsync(HttpClient admin, string? secret = Secret)
    {
        var response = await SaveAsync(admin, ClientId, secret);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IgdbInfo>(Ct))!;
    }

    private static async Task<IgdbInfo> InfoAsync(HttpClient admin) => (await admin.GetFromJsonAsync<IgdbInfo>("/api/igdb", Ct))!;

    private static async Task<(HttpClient Admin, Guid Id)> LoadedAsync(TestServer server, string folder)
    {
        var (admin, id) = await AddGameAsync(server, folder);
        await LoadAsync(admin, id);
        await TestServer.WaitForBackgroundAsync(admin);
        return (admin, id);
    }

    private static async Task RunBackgroundAsync(TestServer server)
    {
        while (await Fetcher(server).FetchNextAsync(Ct))
        {
            // Until nothing is left to fetch.
        }
    }

    private static async Task<MatchDetails> DetailsAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<MatchDetails>($"/api/games/{id}/match", Ct))!;

    private static async Task<(string? Source, string? State)> MatchOfAsync(HttpClient admin, Guid id)
    {
        var match = (await PageAsync(admin, id)).Match;
        return (match.Source, match.State);
    }

    [Fact]
    public async Task The_access_is_tested_saved_and_never_sent_back()
    {
        var web = new FakeWeb();
        var igdb = new FakeIgdb(web);
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        var file = Path.Join(server.Data, "igdb.json");

        Assert.Equal(new IgdbInfo(null, false, null), await InfoAsync(admin));
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync("/api/igdb", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SaveAsync(member)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync("/api/igdb", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(admin, ClientId, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(admin, "mit leerzeichen", Secret)).StatusCode);

        igdb.TwitchStatus = HttpStatusCode.Forbidden;
        var refused = await SaveAsync(admin);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Twitch lehnt den Zugang ab", await refused.Content.ReadAsStringAsync(Ct));
        igdb.TwitchStatus = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(admin)).StatusCode);
        Assert.False(File.Exists(file));

        igdb.TwitchStatus = HttpStatusCode.OK;
        var saved = await SaveAsync(admin, $" {ClientId} ", Secret);
        Assert.DoesNotContain(Secret, await saved.Content.ReadAsStringAsync(Ct));
        Assert.Equal(new IgdbInfo(ClientId, true, null), await InfoAsync(admin));
        Assert.DoesNotContain(Secret, await admin.GetStringAsync("/api/igdb", Ct));
        Assert.Contains(Secret, await File.ReadAllTextAsync(file, Ct));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.DoesNotContain(Secret, new IgdbChange(ClientId, Secret).ToString() + new IgdbConfig(ClientId, Secret));

        // Without the secret the stored one stays, but not for another client ID.
        Assert.Equal(new IgdbInfo(ClientId, true, null), await ConnectAsync(admin, secret: null));
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(admin, "andere", "")).StatusCode);

        // Secret and token go nowhere else.
        Assert.All(igdb.All(), r =>
        {
            Assert.Equal("", r.Address.Query);
            if (r.Address.Host == "id.twitch.tv")
            {
                Assert.Contains($"client_secret={Secret}", r.Body);
                Assert.Null(r.Authorization);
            }
            else
            {
                Assert.Equal(ClientId, r.ClientId);
                Assert.StartsWith("Bearer token", r.Authorization);
                Assert.DoesNotContain(Secret, r.Body);
            }
        });

        var off = await SaveAsync(admin, "", "");
        Assert.Equal(new IgdbInfo(null, false, null), await off.Content.ReadFromJsonAsync<IgdbInfo>(Ct));
        Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task Without_access_nothing_is_asked()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Nebelhafen (2001)");
        await RunBackgroundAsync(server);

        var details = await DetailsAsync(admin, id);
        Assert.Empty(details.Candidates);
        Assert.Null(details.Problem);
        Assert.Equal((null, "unsure"), await MatchOfAsync(admin, id));
        Assert.Empty(igdb.All());
    }

    [Fact]
    public async Task A_sure_game_keeps_its_entry_and_does_not_ask_IGDB_to_decide()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Nebelhafen"}]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        AddSteam(web, 1, "Nebelhafen", 2001);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Nebelhafen (2001)");
        Assert.Equal(("steam:1", "sure"), await MatchOfAsync(admin, id));

        await ConnectAsync(admin);
        await RunBackgroundAsync(server);
        Assert.Equal(("steam:1", "sure"), await MatchOfAsync(admin, id));
        // Only the test of the access.
        Assert.Single(igdb.Queries);

        var details = await DetailsAsync(admin, id);
        Assert.Equal(["steam:1", "igdb:5"], details.Candidates.Select(c => c.Source));
        var listed = details.Candidates[1];
        Assert.Equal(("IGDB", "Nebelhafen", 2001, true), (listed.Shop, listed.Title, listed.Year, listed.Fits));
        Assert.Equal(PictureOf("cover_big_2x-co5"), await SetUpPictureAsync());
        Assert.Equal(("steam:1", "sure"), await MatchOfAsync(admin, id));

        async Task<byte[]> SetUpPictureAsync()
        {
            AddPictures(web, 5);
            return await admin.GetByteArrayAsync(listed.Picture, Ct);
        }
    }

    [Fact]
    public async Task A_guessed_game_becomes_sure_with_IGDB_alone()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        // Parts and versions of a game are no candidates.
        igdb.Games.Add(Game(6, "Nebelhafen", 2001, type: 1));
        igdb.Games.Add(Game(7, "Nebelhafen", 2001, version: 5));
        AddPictures(web, 5);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Nebelhafen (2001)");
        Assert.Equal((null, "unsure"), await MatchOfAsync(admin, id));

        await ConnectAsync(admin);
        await RunBackgroundAsync(server);

        Assert.Equal(("igdb:5", "sure"), await MatchOfAsync(admin, id));
        var page = await PageAsync(admin, id);
        Assert.Equal(("Rollenspiel", "Werkstatt 5", 2001), (page.Genre, page.Developer, page.Year));
        Assert.Equal("https://www.igdb.com/games/spiel-5", page.Match.Address);
        Assert.NotNull(page.Cover);
        // The banner, then the screenshot.
        Assert.Equal(2, page.Pictures.Count);
        // English only, and without the storyline.
        Assert.Equal("Zusammenfassung \\<5>.", page.Description);
        var preview = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/igdb:5", Ct))!;
        Assert.Equal("Zusammenfassung \\<5>.", preview.En);
    }

    [Fact]
    public async Task A_shop_page_with_another_title_is_found_through_IGDB()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Fog Harbour", 2001, otherNames: ["Nebelhafen"], steam: [9, 8]));
        // A demo, and the game itself.
        AddSteam(web, 9, "Fog Harbour Demo", 2001);
        AddSteam(web, 8, "Fog Harbour", 2001);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Nebelhafen (2001)");
        Assert.Equal((null, "unsure"), await MatchOfAsync(admin, id));

        await ConnectAsync(admin);
        await RunBackgroundAsync(server);

        Assert.Equal(("steam:8", "sure"), await MatchOfAsync(admin, id));
        Assert.Equal("Text 8 german.", (await PageAsync(admin, id)).Description);
        Assert.DoesNotContain((await DetailsAsync(admin, id)).Candidates, c => c.Source == "steam:9");
    }

    [Fact]
    public async Task Two_games_of_the_same_name_stay_unsure()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        igdb.Games.Add(Game(6, "Nebelhafen", 2019));
        await using var server = new TestServer(web: web);
        var client = await server.CreateAdminAsync();
        await ConnectAsync(client);
        Directory.CreateDirectory(Path.Join(server.Games, "Nebelhafen"));
        await ScanAsync(client);
        var id = Assert.Single((await TestServer.AllGamesAsync(client)).Games).Id;
        await RunBackgroundAsync(server);
        Assert.Equal("unsure", (await MatchOfAsync(client, id)).State);

        // Looked up again, the guess does not count as proof, although it fits.
        (await SaveAsync(client, "", "")).EnsureSuccessStatusCode();
        await ConnectAsync(client);
        await RunBackgroundAsync(server);
        Assert.Equal("unsure", (await MatchOfAsync(client, id)).State);
    }

    [Fact]
    public async Task While_guesses_are_looked_up_again_they_stay_and_a_decision_wins()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        igdb.Games.Add(Game(6, "Nebelhafen", 2019));
        igdb.Games.Add(Game(7, "Turmfeld", 2001));
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        Directory.CreateDirectory(Path.Join(server.Games, "Nebelhafen"));
        Directory.CreateDirectory(Path.Join(server.Games, "Turmfeld"));
        await ScanAsync(admin);
        await RunBackgroundAsync(server);
        var games = (await TestServer.AllGamesAsync(admin)).Games.OrderBy(g => g.Title).Select(g => g.Id).ToList();
        var (harbour, tower) = (games[0], games[1]);

        await ConnectAsync(admin);
        Assert.Equal("unsure", (await MatchOfAsync(admin, harbour)).State);
        Assert.Equal("unsure", (await MatchOfAsync(admin, tower)).State);
        var choice = await admin.PutAsJsonAsync($"/api/games/{tower}/match", new MatchChange(null, "none"), Ct);
        choice.EnsureSuccessStatusCode();

        // Without an answer the guess waits, and is asked about again later.
        igdb.ApiStatus = HttpStatusCode.ServiceUnavailable;
        await RunBackgroundAsync(server);
        Assert.Equal("unsure", (await MatchOfAsync(admin, harbour)).State);
        igdb.ApiStatus = HttpStatusCode.OK;
        server.Clock.Advance(SourcePauses.Length);
        var asked = igdb.Queries.Count();
        await RunBackgroundAsync(server);
        Assert.True(igdb.Queries.Count() > asked);
        Assert.Equal("unsure", (await MatchOfAsync(admin, harbour)).State);
        Assert.Equal((null, "none"), await MatchOfAsync(admin, tower));

        // Decided, so it is not looked up any more.
        asked = igdb.Queries.Count();
        await RunBackgroundAsync(server);
        Assert.Equal(asked, igdb.Queries.Count());

        // Saving the access again looks once more, and leaves what an admin decided.
        await ConnectAsync(admin);
        await RunBackgroundAsync(server);
        Assert.Equal("unsure", (await MatchOfAsync(admin, harbour)).State);
        Assert.Equal((null, "none"), await MatchOfAsync(admin, tower));
        Assert.True(igdb.Queries.Count() > asked + 1);
    }

    [Fact]
    public async Task An_outage_of_IGDB_does_not_hold_up_other_games()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/?term=Zwei"] = """{"items":[{"id":1,"name":"Zwei"}]}""" };
        var igdb = new FakeIgdb(web);
        AddSteam(web, 1, "Zwei", 2001);
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        await ConnectAsync(admin);
        igdb.ApiStatus = HttpStatusCode.ServiceUnavailable;
        Directory.CreateDirectory(Path.Join(server.Games, "Ahorn (2001)"));
        Directory.CreateDirectory(Path.Join(server.Games, "Zwei (2001)"));
        await ScanAsync(admin);
        await RunBackgroundAsync(server);

        var games = (await TestServer.AllGamesAsync(admin)).Games.OrderBy(g => g.Title).ToList();
        Assert.Null((await MatchOfAsync(admin, games[0].Id)).State);
        Assert.Equal(("steam:1", "sure"), await MatchOfAsync(admin, games[1].Id));
        Assert.Equal("Text 1 german.", (await PageAsync(admin, games[1].Id)).Description);
        Assert.Null((await InfoAsync(admin)).Problem);
    }

    [Fact]
    public async Task An_expired_token_is_renewed_once()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        await ConnectAsync(admin);
        Directory.CreateDirectory(Path.Join(server.Games, "Nebelhafen (2001)"));
        await ScanAsync(admin);
        var id = Assert.Single((await TestServer.AllGamesAsync(admin)).Games).Id;
        Assert.Equal(("igdb:5", "sure"), await MatchOfAsync(admin, id));
        // One for the test of the access, one that is kept.
        Assert.Equal(2, igdb.Tokens);

        igdb.Expired = 2;
        await DetailsAsync(admin, id);
        Assert.Equal(3, igdb.Tokens);
        Assert.Null((await InfoAsync(admin)).Problem);
    }

    [Fact]
    public async Task A_revoked_access_is_switched_off_and_blocks_nothing()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/?term=Zwei"] = """{"items":[{"id":1,"name":"Zwei"}]}""" };
        var igdb = new FakeIgdb(web);
        AddSteam(web, 1, "Zwei", 2001);
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        await ConnectAsync(admin);
        igdb.Expired = int.MaxValue;
        igdb.TwitchStatus = HttpStatusCode.BadRequest;
        Directory.CreateDirectory(Path.Join(server.Games, "Ahorn (2001)"));
        Directory.CreateDirectory(Path.Join(server.Games, "Zwei (2001)"));
        await ScanAsync(admin);
        await RunBackgroundAsync(server);

        var info = await InfoAsync(admin);
        Assert.Contains("Twitch lehnt den Zugang ab", info.Problem);
        var games = (await TestServer.AllGamesAsync(admin)).Games.OrderBy(g => g.Title).ToList();
        Assert.Equal(("steam:1", "sure"), await MatchOfAsync(admin, games[1].Id));
        server.Clock.Advance(SourcePauses.Length);
        await RunBackgroundAsync(server);
        Assert.Equal((null, "unsure"), await MatchOfAsync(admin, games[0].Id));

        // Once it works again, the guessed games are looked up again.
        var asked = igdb.All().Count;
        await DetailsAsync(admin, games[0].Id);
        Assert.Equal(asked, igdb.All().Count);
        igdb.Expired = 0;
        igdb.TwitchStatus = HttpStatusCode.OK;
        igdb.Games.Add(Game(5, "Ahorn", 2001));
        Assert.Null((await ConnectAsync(admin, secret: null)).Problem);
        await RunBackgroundAsync(server);
        Assert.Equal(("igdb:5", "sure"), await MatchOfAsync(admin, games[0].Id));
    }

    [Fact]
    public async Task An_entry_chosen_by_its_address_brings_text_and_pictures()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        igdb.Games.Add(Game(5, "Nebelhafen", 2001));
        AddPictures(web, 5);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Ganz anderer Name");
        await ConnectAsync(admin);

        var address = Uri.EscapeDataString("https://www.igdb.com/games/spiel-5");
        var search = (await admin.GetFromJsonAsync<CandidateSearch>($"/api/games/{id}/match/search?query={address}", Ct))!;
        Assert.Equal("igdb:5", Assert.Single(search.Candidates).Source);

        var response = await admin.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange("igdb:5", "entry"), Ct);
        response.EnsureSuccessStatusCode();
        var page = (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;

        Assert.Equal(("igdb:5", "manual"), (page.Match.Source, page.Match.State));
        Assert.Equal(("Rollenspiel", "Werkstatt 5", 2001), (page.Genre, page.Developer, page.Year));
        Assert.Equal(PictureOf("cover_big_2x-co5"), await admin.GetByteArrayAsync(page.Cover, Ct));
        Assert.Equal(PictureOf("1080p-shot5"), await admin.GetByteArrayAsync(page.Pictures[^1], Ct));
        var folder = Path.Join(server.Games, "Ganz anderer Name");
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(File.ReadAllBytes).ToList();
        // The key art without a logo as banner, the logo in colour.
        Assert.Contains(files, f => f.SequenceEqual(PictureOf("1080p-key5")));
        Assert.Contains(files, f => f.SequenceEqual(PictureOf("logo5")));

        var preview = (await admin.GetFromJsonAsync<EntryPreview>($"/api/games/{id}/match/preview/igdb:5", Ct))!;
        Assert.Null(preview.Problem);
        Assert.All(preview.Pictures, p => Assert.Equal("IGDB", p.Shop));
        Assert.Equal(
            [("banner", 5), ("cover", 1), ("logo", 2), ("screenshots", 1)],
            preview.Pictures.GroupBy(p => p.Kind).Select(g => (g.Key, g.Count())).OrderBy(g => g.Key));
        // Key art first, then the other artworks, screenshots last.
        var banners = preview.Pictures.Where(p => p.Kind == "banner").ToList();
        Assert.Equal(PictureOf("720p-key5"), await admin.GetByteArrayAsync(banners[0].Preview, Ct));

        var art = banners[3];
        var picked = await admin.PutAsJsonAsync(
            $"/api/games/{id}/match", new MatchChange(null, "pictures", Picks: new PicturePicks(Banner: [art.Id])), Ct);
        picked.EnsureSuccessStatusCode();
        var details = await DetailsAsync(admin, id);
        Assert.Equal([art.Id], details.PictureKinds.Single(k => k.Kind == "banner").Picked);
        Assert.DoesNotContain(web.Log, r => r.Address.Host == "images.igdb.com" && r.Address.Query != "");
    }

    [Fact]
    public async Task A_title_with_quotes_is_harmless_and_wishes_never_ask_IGDB()
    {
        var web = new FakeWeb { ["store.steampowered.com/api/storesearch/"] = """{"items":[]}""" };
        var igdb = new FakeIgdb(web);
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server, "Nebelhafen");
        await ConnectAsync(admin);

        var term = Uri.EscapeDataString("Nebel\" ; fields *; \\ hafen");
        await admin.GetFromJsonAsync<CandidateSearch>($"/api/games/{id}/match/search?query={term}", Ct);
        var query = igdb.Queries.Last().Body;
        Assert.StartsWith("search \"Nebel  ; fields *;   hafen\"; fields name,", query);

        var asked = igdb.All().Count;
        foreach (var wish in new[] { "Nebelhafen", "https://www.igdb.com/games/spiel-5", "igdb:5" })
        {
            var result = (await admin.GetFromJsonAsync<WishSearch>($"/api/wishes/search?query={Uri.EscapeDataString(wish)}", Ct))!;
            Assert.Empty(result.Hits);
            Assert.Null(result.Problem);
        }
        var refused = await admin.PostAsJsonAsync("/api/wishes", new WishRequest("igdb:5"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(asked, igdb.All().Count);
    }
}
