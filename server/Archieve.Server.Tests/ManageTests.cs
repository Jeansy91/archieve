using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

/// <summary>The administration: what is still to do about the games, releases and hidden versions.</summary>
public class ManageTests
{
    private const string BeforeManage = "20270101192916_GrosseSpielbilder";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Zip(params string[] names)
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create))
            foreach (var name in names)
                zip.CreateEntry(name);
        return content.ToArray();
    }

    private static void Write(TestServer server, string path, byte[]? content = null)
    {
        var file = Path.Combine(server.Games, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content ?? []);
    }

    private static async Task ScanAsync(HttpClient admin)
    {
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
    }

    private static async Task<ManageGame> GameAsync(HttpClient admin, string title) =>
        (await TestServer.ManageAsync(admin)).Games.Single(g => g.Title == title);

    /// <summary>Start files are looked for in the background.</summary>
    private static async Task<ManageList> WaitForGuessesAsync(HttpClient admin, params string[] except)
    {
        while (true)
        {
            var list = await TestServer.ManageAsync(admin);
            if (list.Games.All(g => g.State != "checking" || except.Contains(g.Title)))
                return list;
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>Assigns a game without asking any website.</summary>
    private static async Task AssignAsync(HttpClient admin, Guid id) =>
        (await admin.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange(null, "none"), Ct)).EnsureSuccessStatusCode();

    private static async Task<List<Guid>> LibraryAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games.Select(g => g.Id)];

    private static async Task<List<Guid>> ReleasesAsync(HttpClient admin, string address, params Release[] games)
    {
        var response = await admin.PostAsJsonAsync($"/api/manage/{address}", new ReleaseRequest([.. games]), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ReleaseResult>(Ct))!.Changed;
    }

    private static Task<HttpResponseMessage> HideAsync(HttpClient client, Guid id, params HiddenVersion?[] hidden) =>
        client.PutAsJsonAsync($"/api/games/{id}/versions/hidden", new HiddenVersionsChange([.. hidden]), Ct);

    private static async Task<GameContent> VersionsAsync(HttpClient client, Guid id, string query = "") =>
        (await client.GetFromJsonAsync<GameContent>($"/api/games/{id}/versions{query}", Ct))!;

    private static async Task<GamePage> PageAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!;

    private static (string?, bool, bool)[] Described(GameContent content) =>
        [.. content.Versions.Select(v => ($"{v.Version} {v.System}", v.IsNewest, v.IsOffered))];

    /// <summary>A scanned and assigned game with these files.</summary>
    private static async Task<(HttpClient Admin, Guid Id)> AddGameAsync(TestServer server, params (string Name, byte[] Content)[] files)
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (name, content) in files)
        {
            Write(server, $"Alpha/{name}", content);
            File.SetLastWriteTimeUtc(Path.Combine(server.Games, "Alpha", name), day = day.AddDays(1));
        }
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var id = (await GameAsync(admin, "Alpha")).Id;
        await AssignAsync(admin, id);
        return (admin, id);
    }

    [Fact]
    public async Task Every_game_says_what_is_still_to_do()
    {
        await using var server = new TestServer();
        Write(server, "Bereit/v1.0.zip", Zip("Bereit.exe"));
        Write(server, "Klar/v1.0.zip", Zip("Klar.exe", "Tool.exe", "unins000.exe"));
        Write(server, "Einzig/v1.0-linux.zip", Zip("start.sh"));
        Write(server, "Mehrere/v1.0.zip", Zip("Mehrere_x64.exe", "Mehrere_x86.exe"));
        Write(server, "Nichts/v1.0.zip", Zip("setup.exe", "unins000.exe"));
        Write(server, "Kaputt/v1.0.zip", [1, 2, 3]);
        Write(server, "Gog/setup_gog_1.0_(14553).exe");
        Write(server, "Abbild/spiel.iso");
        Write(server, "Versteckt/v1.0.zip", Zip("Versteckt.exe"));
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var games = (await TestServer.ManageAsync(admin)).Games;
        foreach (var game in games)
            await AssignAsync(admin, game.Id);
        Guid Id(string title) => games.Single(g => g.Title == title).Id;
        await TestServer.ReleaseAsync(admin, Id("Bereit"));
        (await HideAsync(admin, Id("Versteckt"), new HiddenVersion("windows", "v1.0"))).EnsureSuccessStatusCode();

        var list = await WaitForGuessesAsync(admin);
        Assert.Equal(
            [
                ("Abbild", "unsupported", null, null, null, null),
                ("Bereit", "ready", "v1.0.zip", "windows", "Spiel.exe", null),
                ("Einzig", "clear", "v1.0-linux.zip", "linux", "start.sh", null),
                ("Gog", "gog", null, null, null, null),
                ("Kaputt", "choose", "v1.0.zip", "windows", null, "unreadable"),
                ("Klar", "clear", "v1.0.zip", "windows", "Klar.exe", null),
                ("Mehrere", "choose", "v1.0.zip", "windows", null, "several"),
                ("Nichts", "choose", "v1.0.zip", "windows", null, "none"),
                ("Versteckt", "hidden", null, null, null, null),
            ],
            list.Games.Select(g => (g.Title, g.State, g.Package, g.System, g.StartFile, g.StartProblem)));
        Assert.Equal([server.Games], list.Folders);
        Assert.Equal(server.Clock.GetUtcNow().UtcDateTime, list.LastScan);
        Assert.All(list.Games, g => Assert.Equal((g.Title, null), (g.Folder, g.Suggestion)));
        // A guess releases nothing, and neither does an installer from GOG.
        Assert.Equal([Id("Bereit")], await LibraryAsync(admin));
        Assert.DoesNotContain("Klar.exe", await File.ReadAllTextAsync(Path.Combine(server.Games, "Klar", "game.nfo"), Ct));

        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        var page = await PageAsync(member, Id("Klar"));
        Assert.Equal((false, null), (page.IsReady, page.Folder));
        page = await PageAsync(admin, Id("Bereit"));
        Assert.Equal((true, "Bereit"), (page.IsReady, page.Folder));

        // Nobody has looked into the folder yet.
        await using (var scope = server.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ArchieveDb>().Games.Where(g => g.Title == "Klar")
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.StartGuessState, (string?)null), Ct);
        Assert.Equal("checking", (await GameAsync(admin, "Klar")).State);
    }

    // Two games of the same name, so a folder without a year stays doubtful.
    private static FakeWeb TwoAlphas()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"},{"id":2,"name":"Alpha"}]}""",
        };
        foreach (var (id, year) in new[] { (1, 2000), (2, 2020) })
            foreach (var language in new[] { "german", "english" })
                web[$"store.steampowered.com/api/appdetails?appids={id}&l={language}"] = JsonSerializer.Serialize(
                    new Dictionary<string, object>
                    {
                        [$"{id}"] = new { success = true, data = new { name = "Alpha", release_date = new { date = $"1. Okt. {year}" } } },
                    });
        return web;
    }

    [Fact]
    public async Task A_game_is_pending_until_it_is_looked_up_and_a_doubtful_one_stays_out()
    {
        var web = TwoAlphas();
        web.Failures["store.steampowered.com"] = HttpStatusCode.ServiceUnavailable;
        await using var server = new TestServer(web: web);
        Write(server, "Alpha/v1.0.zip", Zip("Alpha.exe"));
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var game = await GameAsync(admin, "Alpha");
        Assert.Equal("pending", game.State);

        web.Failures.Clear();
        await ScanAsync(admin);
        await TestServer.ReleaseAsync(admin, game.Id);
        game = await GameAsync(admin, "Alpha");
        Assert.Equal(("match", "Alpha", "steam:1", null), (game.State, game.Suggestion, game.SuggestionSource, game.StartFile));
        Assert.StartsWith("https://store.steampowered.com/app/1", game.SuggestionAddress);
        Assert.Empty(await LibraryAsync(admin));
    }

    [Fact]
    public async Task A_release_puts_a_game_into_the_library_and_can_be_taken_back()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.zip", Zip("Alpha.exe")));
        var release = new Release(id, "windows", @"Bin\Alpha.exe");
        Assert.Empty(await LibraryAsync(admin));

        Assert.Equal([id], await ReleasesAsync(admin, "releases", release, new Release(Guid.NewGuid(), "windows", "a.exe")));
        Assert.Equal([id], await LibraryAsync(admin));
        Assert.Equal([new StartEntry("windows", "Bin/Alpha.exe")], (await PageAsync(admin, id)).StartEntries);
        var nfo = Path.Combine(server.Games, "Alpha", "game.nfo");
        Assert.Equal("Bin/Alpha.exe", XDocument.Load(nfo).Root!.Element("startfiles")!.Element("windows")!.Value);
        // A game that has an entry keeps it.
        Assert.Empty(await ReleasesAsync(admin, "releases", new Release(id, "windows", "b.exe")));

        Assert.Empty(await ReleasesAsync(admin, "releases/undo", new Release(id, "windows", "b.exe")));
        Assert.Equal([id], await ReleasesAsync(admin, "releases/undo", release));
        Assert.Empty(await LibraryAsync(admin));
        Assert.Equal("clear", (await WaitForGuessesAsync(admin)).Games.Single().State);

        // What somebody changed since stays.
        var changes = new StartEntryChange[][]
        {
            [new("Bin/Alpha.exe", "Spiel")], [new("Bin/Alpha.exe", Arguments: "-x")], [new("Bin/Alpha.exe"), new("b.exe")],
        };
        foreach (var entries in changes)
        {
            (await admin.PutAsJsonAsync($"/api/games/{id}/start-files/windows", new StartEntriesChange([.. entries]), Ct))
                .EnsureSuccessStatusCode();
            Assert.Empty(await ReleasesAsync(admin, "releases/undo", release));
        }
        Assert.Equal([id], await LibraryAsync(admin));

        Release?[][] bad =
        [
            [], [null], [new(id, "amiga", "a.exe")], [new(id, "windows", "../a.exe")], [new(id, "windows", "")],
            [.. Enumerable.Repeat(release, 1001)],
        ];
        foreach (var games in bad)
            foreach (var address in new[] { "releases", "releases/undo" })
                Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(
                    $"/api/manage/{address}", new ReleaseRequest([.. games]), Ct)).StatusCode);
    }

    [Fact]
    public async Task Hidden_versions_are_not_offered()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server,
            ("v1.0.zip", Zip("Alpha.exe")), ("v1.1.zip", Zip("a.exe", "b.exe")), ("v1.0-linux.zip", Zip("start.sh")));
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        await TestServer.ReleaseAsync(admin, id);

        var response = await HideAsync(admin, id, new HiddenVersion("windows", "V1.1"), new HiddenVersion("windows", "v9"));
        response.EnsureSuccessStatusCode();
        (string?, bool, bool)[] all = [("v1.1 windows", false, false), ("v1.0 windows", true, true), ("v1.0 linux", true, true)];
        Assert.Equal(all, Described((await response.Content.ReadFromJsonAsync<GameContent>(Ct))!));
        Assert.Equal(all, Described(await VersionsAsync(admin, id, "?all=true")));
        foreach (var offered in new[] { await VersionsAsync(admin, id), await VersionsAsync(member, id, "?all=true") })
        {
            Assert.Equal(all[1..], Described(offered));
            Assert.Equal(["v1.0-linux.zip", "v1.0.zip"], offered.Packages.Select(p => p.Name));
        }
        Assert.Equal("v1.0.zip", (await GameAsync(admin, "Alpha")).Package);

        var nfo = Path.Combine(server.Games, "Alpha", "game.nfo");
        Assert.Equal(
            [("windows", "V1.1"), ("windows", "v9")],
            XDocument.Load(nfo).Root!.Element("hiddenversions")!.Elements("version")
                .Select(e => (e.Attribute("system")!.Value, e.Value)));

        // Start files come from the newest offered version, or from the newest at all if none is offered.
        async Task<List<string>> CandidatesAsync() =>
            [.. (await admin.GetFromJsonAsync<StartCandidateList>($"/api/games/{id}/start-files/windows/candidates", Ct))!
                .Files.Select(f => f.Path)];
        Assert.Equal(["Alpha.exe"], await CandidatesAsync());
        (await HideAsync(admin, id, new("windows", "v1.0"), new("windows", "v1.1"))).EnsureSuccessStatusCode();
        Assert.Equal(["a.exe", "b.exe"], await CandidatesAsync());
        // The start file is for Windows, of which nothing is offered any more.
        Assert.Empty(await LibraryAsync(admin));
        var game = Assert.Single((await WaitForGuessesAsync(admin)).Games);
        Assert.Equal(("clear", "linux", "start.sh"), (game.State, game.System, game.StartFile));
        (await HideAsync(admin, id, new("windows", "v1.0"), new("windows", "v1.1"), new("linux", "v1.0")))
            .EnsureSuccessStatusCode();
        Assert.Equal("hidden", (await GameAsync(admin, "Alpha")).State);
        Assert.Empty((await VersionsAsync(member, id)).Versions);

        (await HideAsync(admin, id)).EnsureSuccessStatusCode();
        Assert.Equal([id], await LibraryAsync(member));

        foreach (var body in new[] { "{}", "null", """{"hidden":[null]}""", """{"hidden":[{"system":"amiga"}]}""" })
        {
            var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.BadRequest,
                (await admin.PutAsync($"/api/games/{id}/versions/hidden", content, Ct)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await HideAsync(admin, Guid.NewGuid())).StatusCode);
    }

    [Fact]
    public async Task An_update_may_start_from_a_hidden_version()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.zip", Zip("Alpha.exe")), ("v1.0-to-v1.1.zip", Zip("b.exe")));

        (await HideAsync(admin, id, new HiddenVersion("windows", "v1.0"))).EnsureSuccessStatusCode();

        var content = await VersionsAsync(admin, id);
        Assert.Equal(["v1.0.zip", "v1.0-to-v1.1.zip"], Assert.Single(content.Versions).Packages);
        Assert.Equal(2, content.Packages.Count);
        Assert.Equal("v1.0-to-v1.1.zip", (await GameAsync(admin, "Alpha")).Package);
    }

    [Fact]
    public async Task Releases_and_hidden_versions_survive_the_loss_of_the_database()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.zip", Zip("Alpha.exe")), ("v1.1.zip", Zip("Alpha.exe")));
        (await HideAsync(admin, id, new HiddenVersion("windows", "v1.1"))).EnsureSuccessStatusCode();
        await TestServer.ReleaseAsync(admin, id);

        await using var second = new TestServer();
        Directory.Move(Path.Combine(server.Games, "Alpha"), Path.Combine(second.Games, "Alpha"));
        var admin2 = await second.CreateAdminAsync();
        await ScanAsync(admin2);

        Assert.Equal([id], await LibraryAsync(admin2));
        Assert.Equal("v1.0", Assert.Single((await VersionsAsync(admin2, id)).Versions).Version);

        // A missing element says nothing, an empty one that nothing is hidden.
        var nfo = Path.Combine(second.Games, "Alpha", "game.nfo");
        async Task<int> EditedAsync(Action<XElement> edit)
        {
            var document = XDocument.Load(nfo);
            edit(document.Root!.Element("hiddenversions")!);
            document.Save(nfo);
            await ScanAsync(admin2);
            return (await VersionsAsync(admin2, id)).Versions.Count;
        }
        Assert.Equal(1, await EditedAsync(e => e.Remove()));
        var restored = XDocument.Load(nfo);
        restored.Root!.Element("hiddenversions")?.Remove();
        restored.Root!.Add(new XElement("hiddenversions", new XElement("version", new XAttribute("system", "amiga"))));
        restored.Save(nfo);
        Assert.Equal(1, await EditedAsync(_ => { }));
        Assert.Equal(2, await EditedAsync(e => e.RemoveNodes()));
    }

    [Fact]
    public async Task A_database_from_before_is_filled_without_a_scan()
    {
        await using var server = new TestServer();
        Write(server, "Alt/v1.0.zip", Zip("Alt.exe"));
        Write(server, "Neu/v1.0.zip", Zip("Neu.exe"));
        var (ready, open, gone) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var options = new DbContextOptionsBuilder<ArchieveDb>()
            .UseSqlite($"Data Source={Path.Combine(server.Data, "archieve.db")};Pooling=False").Options;
        await using (var db = new ArchieveDb(options))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeManage, Ct);
            foreach (var (id, name, entries) in new[]
            {
                (ready, "Alt", """[{"System":"windows","Path":"Alt.exe","Name":null,"Arguments":null}]"""),
                (open, "Neu", "[]"),
                (gone, "Weg", "[]"),
            })
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO Games (Id, Title, Folder, Size, IsGog, AddedAt, IsMissing, PictureCount, ReloadRequested,
                        PicturesReloadRequested, ReplacePictures, WritingRequested, SmallPictures, StartEntries, MoreTexts,
                        PictureEntries, Picks, MatchState)
                    VALUES ({id}, {name}, {name}, 0, 0, '2026-01-01 00:00:00', 0, 0, 0, 0, 0, 0, 0, {entries}, '[]', '[]',
                        '[]', 'none')
                    """, Ct);
        }

        var admin = await server.CreateAdminAsync();
        var games = (await WaitForGuessesAsync(admin, "Weg")).Games;

        Assert.Equal(
            [("Alt", "ready", "Alt.exe"), ("Neu", "clear", "Neu.exe"), ("Weg", "checking", null)],
            games.Select(g => (g.Title, g.State, g.StartFile)));
        Assert.Equal([ready], await LibraryAsync(admin));
        Assert.Null((await TestServer.ManageAsync(admin)).LastScan);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_keeps_its_games()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.zip", Zip("Alpha.exe")));
        await TestServer.ReleaseAsync(admin, id);

        Directory.Delete(server.Games, recursive: true);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/library/scan", null, Ct)).StatusCode);
        // The change is kept, but what the folder held is not forgotten.
        Assert.Equal(HttpStatusCode.Conflict, (await HideAsync(admin, id, new HiddenVersion("linux", "v1.0"))).StatusCode);
        Assert.Equal([id], await LibraryAsync(admin));
        var game = await GameAsync(admin, "Alpha");
        Assert.Equal(("ready", "v1.0.zip"), (game.State, game.Package));
    }

    [Fact]
    public async Task Only_admins_manage()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.zip", Zip("Alpha.exe")));
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        var body = new ReleaseRequest([new(id, "windows", "Alpha.exe")]);

        foreach (var (client, status) in new[] { (member, HttpStatusCode.Forbidden), (server.CreateClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(status, (await client.GetAsync("/api/manage/games", Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsJsonAsync("/api/manage/releases", body, Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsJsonAsync("/api/manage/releases/undo", body, Ct)).StatusCode);
            Assert.Equal(status, (await HideAsync(client, id)).StatusCode);
        }
        Assert.Empty(await LibraryAsync(admin));
    }

    [Fact]
    public async Task A_wish_is_done_once_its_game_is_ready()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"}]}""",
        };
        foreach (var language in new[] { "german", "english" })
            web[$"store.steampowered.com/api/appdetails?appids=1&l={language}"] =
                """{"1":{"success":true,"data":{"name":"Alpha","release_date":{"date":"1. Okt. 2000"}}}}""";
        await using var server = new TestServer(web: web);
        var admin = await server.CreateAdminAsync();
        var (anna, _) = await server.CreateMemberAsync(admin, "Anna");
        var (ben, _) = await server.CreateMemberAsync(admin, "Ben");
        (await anna.PostAsJsonAsync("/api/wishes", new WishRequest("steam:1"), Ct)).EnsureSuccessStatusCode();
        async Task<WishInfo> WishAsync(HttpClient client) =>
            Assert.Single((await client.GetFromJsonAsync<List<WishInfo>>("/api/wishes", Ct))!);
        async Task<int> WaitingAsync() => (await admin.GetFromJsonAsync<WishNews>("/api/wishes/news", Ct))!.Waiting;
        async Task<WishGame> HitAsync() =>
            (await ben.GetFromJsonAsync<WishSearch>("/api/wishes/search?query=Alpha", Ct))!.Hits.Single().Game!;

        Write(server, "Alpha (2000)/v1.0.zip", Zip("Alpha.exe"));
        await ScanAsync(admin);
        var id = (await GameAsync(admin, "Alpha")).Id;

        var wish = await WishAsync(admin);
        Assert.Equal(("open", null, id, true), (wish.State, wish.Game, wish.Suggestion!.Id, wish.Suggestion.IsWaiting));
        Assert.Equal(1, await WaitingAsync());
        (await admin.PutAsJsonAsync($"/api/wishes/{wish.Id}", new WishChange("accepted"), Ct)).EnsureSuccessStatusCode();
        Assert.Equal(0, await WaitingAsync());
        Assert.False((await HitAsync()).IsReady);
        var refused = await ben.PostAsJsonAsync("/api/wishes", new WishRequest("steam:1"), Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("„Alpha“ liegt schon auf dem Server und wird noch vorbereitet.",
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
        (await anna.PostAsync("/api/wishes/seen", null, Ct)).EnsureSuccessStatusCode();

        await TestServer.ReleaseAsync(admin, id);
        wish = await WishAsync(anna);
        Assert.Equal(("done", true, id, true), (wish.State, wish.IsNew, wish.Game!.Id, wish.Game.IsReady));
        Assert.True((await HitAsync()).IsReady);

        await ReleasesAsync(admin, "releases/undo", new Release(id, "windows", "Spiel.exe"));
        wish = await WishAsync(anna);
        Assert.Equal(("done", false), (wish.State, wish.Game!.IsReady));
    }
}
