using System.Net.Http.Json;
using System.Xml.Linq;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Archieve.Server.Tests;

public class MediaTests
{
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 2];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeWeb Web() => new()
    {
        ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":400,"name":"Portal"}]}""",
        ["store.steampowered.com/api/appdetails"] = """
            {"400":{"success":true,"data":{"short_description":"Rätsel & <b>Kuchen</b>.","genres":[{"description":"Action"}],
              "developers":["Valve"],"release_date":{"date":"10. Okt. 2007"},
              "screenshots":[{"path_full":"https://shared.akamai.steamstatic.com/0.jpg"}]}}}
            """,
        ["shared.akamai.steamstatic.com/0.jpg"] = "bild",
        ["shared.akamai.steamstatic.com/store_item_assets/steam/apps/400/library_600x900.jpg"] = "bild",
        ["shared.akamai.steamstatic.com/store_item_assets/steam/apps/400/library_hero.jpg"] = "bild",
        // Only SteamGridDB has a logo.
        ["www.steamgriddb.com/api/v2/search/autocomplete/Portal"] = """{"data":[{"id":7,"name":"Portal"}]}""",
        ["www.steamgriddb.com/api/v2/logos/game/7"] = """{"data":[{"id":3,"url":"https://cdn2.steamgriddb.com/logo/a.png"}]}""",
        ["cdn2.steamgriddb.com/logo/a.png"] = "bild",
    };

    /// <summary>Scans and waits until the background work is done.</summary>
    private static async Task<LibraryInfo> ScanAsync(HttpClient admin)
    {
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        return await TestServer.WaitForBackgroundAsync(admin);
    }

    private static async Task<GamePage> PageAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!;

    private static string[] FilesIn(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Where(File.Exists).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal)];

    private static async Task<(HttpClient Admin, GamePage Page)> AddPortalAsync(TestServer server, string name = "Portal (2007)")
    {
        var folder = Directory.CreateDirectory(Path.Join(server.Games, name)).FullName;
        foreach (var version in new[] { "v1.0.7z", "b7.7z" })
            await File.WriteAllTextAsync(Path.Join(folder, version), "spiel", Ct);
        var admin = await server.CreateAdminAsync();
        var id = Assert.Single((await ScanAsync(admin)).Games).Id;
        await admin.PostAsync($"/api/games/{id}/details", null, Ct);
        return (admin, await PageAsync(admin, id));
    }

    // Steam has banner and logo, and SteamGridDB has its own of both.
    private static FakeWeb BothHavePictures()
    {
        var web = Web();
        web["shared.akamai.steamstatic.com/store_item_assets/steam/apps/400/library_hero.jpg"] = "bild:steambanner";
        web["shared.akamai.steamstatic.com/store_item_assets/steam/apps/400/logo.png"] = "bild:steamlogo";
        AddGrid(web, 400);
        return web;
    }

    private static void AddGrid(FakeWeb web, int app)
    {
        foreach (var (list, name) in new[] { ("heroes", "gridbanner"), ("logos", "gridlogo") })
        {
            web[$"www.steamgriddb.com/api/v2/{list}/steam/{app}"] =
                $$"""{"data":[{"id":9,"url":"https://cdn2.steamgriddb.com/{{name}}.jpg"}]}""";
            web[$"cdn2.steamgriddb.com/{name}.jpg"] = $"bild:{name}";
        }
    }

    // What was downloaded, by the name the fake internet gave it.
    private static async Task<string> NameOfAsync(string file) =>
        System.Text.Encoding.UTF8.GetString((await File.ReadAllBytesAsync(file, Ct))[FakeWeb.Picture.Length..]);

    [Theory]
    [InlineData("has them", ":gridbanner", ":gridlogo")]
    // Without an answer worth taking, Steam is next.
    [InlineData("has none", ":steambanner", ":steamlogo")]
    [InlineData("no picture", ":steambanner", ":steamlogo")]
    [InlineData("fails", ":steambanner", ":steamlogo")]
    public async Task Banner_and_logo_come_from_SteamGridDB_first(string grid, string banner, string logo)
    {
        var web = BothHavePictures();
        if (grid == "has none")
        {
            web["www.steamgriddb.com/api/v2/heroes/steam/400"] = """{"data":[]}""";
            web["www.steamgriddb.com/api/v2/logos/steam/400"] = """{"data":[]}""";
            web["www.steamgriddb.com/api/v2/logos/game/7"] = """{"data":[]}""";
        }
        if (grid == "no picture")
        {
            web["cdn2.steamgriddb.com/gridbanner.jpg"] = "<html>";
            web["cdn2.steamgriddb.com/gridlogo.jpg"] = "<html>";
        }
        if (grid == "fails")
            web.Failures["www.steamgriddb.com"] = System.Net.HttpStatusCode.ServiceUnavailable;
        await using var server = new TestServer(web: web);

        await AddPortalAsync(server);

        var folder = Path.Join(server.Games, "Portal (2007)");
        Assert.Equal(banner, await NameOfAsync(Path.Join(folder, "banner.jpg")));
        Assert.Equal(logo, await NameOfAsync(Path.Join(folder, "logo.jpg")));
    }

    [Fact]
    public async Task SteamGridDB_is_asked_about_every_entry_before_any_shop()
    {
        var web = BothHavePictures();
        // SteamGridDB knows only the second entry, by its Steam id.
        web["www.steamgriddb.com/api/v2/search/autocomplete/Portal"] = """{"data":[]}""";
        web["www.steamgriddb.com/api/v2/heroes/steam/400"] = """{"data":[]}""";
        web["www.steamgriddb.com/api/v2/logos/steam/400"] = """{"data":[]}""";
        AddGrid(web, 620);
        await using var server = new TestServer(web: web);
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Portal (2007)")).FullName;
        await File.WriteAllTextAsync(Path.Join(folder, "game.nfo"), """
            <game><source match="manual">steam:400</source><source match="manual">steam:620</source></game>
            """, Ct);

        await AddPortalAsync(server);

        Assert.Equal(":gridbanner", await NameOfAsync(Path.Join(folder, "banner.jpg")));
        Assert.Equal(":gridlogo", await NameOfAsync(Path.Join(folder, "logo.jpg")));
    }

    [Fact]
    public async Task An_own_banner_stays_although_SteamGridDB_has_one()
    {
        await using var server = new TestServer(web: BothHavePictures());
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Portal (2007)")).FullName;
        await File.WriteAllBytesAsync(Path.Join(folder, "banner.png"), Png, Ct);

        await AddPortalAsync(server);

        Assert.Equal(Png, await File.ReadAllBytesAsync(Path.Join(folder, "banner.png"), Ct));
        Assert.False(File.Exists(Path.Join(folder, "banner.jpg")));
        Assert.Equal(":gridlogo", await NameOfAsync(Path.Join(folder, "logo.jpg")));
    }

    [Fact]
    public async Task Everything_about_a_game_survives_the_loss_of_the_database()
    {
        await using var server = new TestServer(web: Web());
        var (admin, page) = await AddPortalAsync(server);
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/edition", new EditionChange("Kuchen <Edition>"), Ct);
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/description", new DescriptionChange("# Mein Text\n\nmit *Markdown*"), Ct);
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/versions/order", new VersionOrderChange(["b7", "v1.0"]), Ct);
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/start-files/windows", new StartEntriesChange([new(@"Bin\Portal.exe")]), Ct);
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/start-files/linux", new StartEntriesChange([new("portal.sh")]), Ct);
        page = await PageAsync(admin, page.Id);

        var folder = Path.Join(server.Games, "Portal (2007)");
        string[] expected = ["Screenshots/01.jpg", "b7.7z", "banner.jpg", "cover.jpg", "game.nfo", "logo.jpg", "v1.0.7z"];
        Assert.Equal(expected, FilesIn(folder));
        Assert.Equal("spiel", await File.ReadAllTextAsync(Path.Join(folder, "b7.7z"), Ct));

        // Another server with an empty database and without internet.
        var silent = new FakeWeb();
        await using var second = new TestServer(web: silent);
        Directory.Move(folder, Path.Join(second.Games, "Portal (2007)"));
        var admin2 = await second.CreateAdminAsync();
        await ScanAsync(admin2);
        var again = await PageAsync(admin2, page.Id);

        Assert.Equal(
            (page.Title, "Kuchen <Edition>", "# Mein Text\n\nmit *Markdown*", true, "Action", "Valve", 2007, page.AddedAt, false),
            (again.Title, again.Edition, again.Description, again.HasOwnDescription, again.Genre, again.Developer, again.Year, again.AddedAt, again.DetailsPending));
        Assert.Equal(new StartFiles("Bin/Portal.exe", "portal.sh", null), again.StartFiles);
        Assert.Equal(0, silent.Requests);
        foreach (var address in again.Pictures.Append(again.Cover!).Append(again.Logo!))
            Assert.Equal(FakeWeb.Picture, await admin2.GetByteArrayAsync(address, Ct));
        Assert.Equal(2, again.Pictures.Count);
        var versions = (await admin2.GetFromJsonAsync<GameContent>($"/api/games/{page.Id}/versions", Ct))!;
        Assert.Equal((true, "b7"), (versions.IsSortedByHand, versions.Versions[0].Version));

        // The text from the shop can still be brought back.
        await admin2.PutAsJsonAsync($"/api/games/{page.Id}/description", new DescriptionChange(null), Ct);
        Assert.Equal("Rätsel & Kuchen.", (await PageAsync(admin2, page.Id)).Description);
        Assert.Equal(expected, FilesIn(Path.Join(second.Games, "Portal (2007)")));
    }

    [Fact]
    public async Task What_people_change_in_the_folder_counts_and_other_elements_stay()
    {
        await using var server = new TestServer(web: Web());
        var (admin, page) = await AddPortalAsync(server);
        var folder = Path.Join(server.Games, "Portal (2007)");
        var nfo = Path.Join(folder, "game.nfo");

        var document = XDocument.Load(nfo);
        document.Root!.Element("title")!.Value = "Portal Eins";
        document.Root.Element("genre")!.Value = "";
        document.Root.Add(new XElement("playtime", "3 Stunden"));
        document.Save(nfo);
        File.Delete(Path.Join(folder, "logo.jpg"));
        await File.WriteAllBytesAsync(Path.Join(folder, "logo.png"), Png, Ct);
        await File.WriteAllBytesAsync(Path.Join(folder, "Screenshots", "02.png"), Png, Ct);
        // Even if an admin is faster than the scan.
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/edition", new EditionChange("Gold"), Ct);

        await ScanAsync(admin);
        var changed = await PageAsync(admin, page.Id);
        Assert.Equal(("Portal Eins", "Gold", null, "Valve"), (changed.Title, changed.Edition, changed.Genre, changed.Developer));
        Assert.Equal(Png, await admin.GetByteArrayAsync(changed.Logo!, Ct));
        Assert.Equal(Png, await admin.GetByteArrayAsync(changed.Pictures[2], Ct));
        Assert.Equal("3 Stunden", XDocument.Load(nfo).Root!.Element("playtime")!.Value);
        Assert.False(File.Exists(Path.Join(folder, "logo.jpg")));
    }

    [Fact]
    public async Task Start_files_edited_in_the_folder_count_if_they_are_allowed()
    {
        await using var server = new TestServer(web: Web());
        var (admin, page) = await AddPortalAsync(server);
        var nfo = Path.Join(server.Games, "Portal (2007)", "game.nfo");
        foreach (var system in new[] { "windows", "linux", "mac" })
            await admin.PutAsJsonAsync($"/api/games/{page.Id}/start-files/{system}", new StartEntriesChange([new($"{system}.bin")]), Ct);

        async Task<StartFiles> EditAsync(Action<XElement> edit)
        {
            var document = XDocument.Load(nfo);
            edit(document.Root!.Element("startfiles")!);
            document.Save(nfo);
            await ScanAsync(admin);
            return (await PageAsync(admin, page.Id)).StartFiles;
        }

        var files = await EditAsync(start =>
        {
            start.Element("windows")!.Value = @" Bin\Other.exe ";
            start.Element("linux")!.Value = "";
            start.Element("mac")!.Value = "../x.exe";
            start.Add(new XElement("android", "game.apk"));
        });
        Assert.Equal(new StartFiles("Bin/Other.exe", null, "mac.bin"), files);

        files = await EditAsync(start => start.Element("windows")!.Remove());
        Assert.Equal(new StartFiles("Bin/Other.exe", null, "mac.bin"), files);
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/edition", new EditionChange("Gold"), Ct);
        var written = XDocument.Load(nfo).Root!.Element("startfiles")!;
        Assert.Equal(("game.apk", "Bin/Other.exe"), (written.Element("android")!.Value, written.Element("windows")!.Value));

        files = await EditAsync(start => start.Parent!.Element("startfiles")!.Remove());
        Assert.Equal(new StartFiles("Bin/Other.exe", null, "mac.bin"), files);

        // Writing again keeps what others added.
        await admin.PutAsJsonAsync($"/api/games/{page.Id}/start-files/linux", new StartEntriesChange([new("run.sh")]), Ct);
        Assert.Equal("run.sh", XDocument.Load(nfo).Root!.Element("startfiles")!.Element("linux")!.Value);
    }

    [Theory]
    [InlineData("  .oO Gruppe Oo.  ")]
    [InlineData("<movie><title>Film</title></movie>")]
    [InlineData("<!DOCTYPE game [<!ENTITY a \"b\">]><game><title>&a;</title></game>")]
    public async Task Files_of_others_are_left_alone(string content)
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Portal")).FullName;
        await File.WriteAllTextAsync(Path.Join(folder, "game.nfo"), content, Ct);
        await File.WriteAllBytesAsync(Path.Join(folder, "Folder.png"), Png, Ct);
        var admin = await server.CreateAdminAsync();

        var library = await ScanAsync(admin);
        Assert.Null(library.CoverProblem);
        Assert.Equal("Portal", Assert.Single(library.Games).Title);
        Assert.Equal(content, await File.ReadAllTextAsync(Path.Join(folder, "game.nfo"), Ct));
        Assert.Equal(["Folder.png", "game.nfo"], FilesIn(folder));
    }

    [Fact]
    public async Task A_renamed_folder_stays_the_same_game_and_a_copy_becomes_another()
    {
        await using var server = new TestServer(web: Web());
        var (admin, page) = await AddPortalAsync(server);
        var renamed = Path.Join(server.Games, "Portal Classic [Gold] (2008)");
        Directory.Move(Path.Join(server.Games, "Portal (2007)"), renamed);

        var game = Assert.Single((await ScanAsync(admin)).Games);
        Assert.Equal((page.Id, "Portal Classic", "Gold", 2008), (game.Id, game.Title, game.Edition, game.Year));

        var copy = Directory.CreateDirectory(Path.Join(server.Games, "Kopie")).FullName;
        File.Copy(Path.Join(renamed, "game.nfo"), Path.Join(copy, "game.nfo"));
        Assert.Equal(2, (await ScanAsync(admin)).Games.Select(g => g.Id).Distinct().Count());
        Assert.NotEqual(
            XDocument.Load(Path.Join(copy, "game.nfo")).Root!.Element("id")!.Value,
            XDocument.Load(Path.Join(renamed, "game.nfo")).Root!.Element("id")!.Value);
    }

    [Fact]
    public async Task An_archive_keeps_its_details_next_to_it()
    {
        await using var server = new TestServer(web: Web());
        await File.WriteAllTextAsync(Path.Join(server.Games, "Portal.zip"), "spiel", Ct);
        var admin = await server.CreateAdminAsync();
        var id = Assert.Single((await ScanAsync(admin)).Games).Id;
        await admin.PostAsync($"/api/games/{id}/details", null, Ct);
        string[] expected = ["Portal-banner.jpg", "Portal-logo.jpg", "Portal-screenshot-01.jpg", "Portal.jpg", "Portal.nfo", "Portal.zip"];
        Assert.Equal(expected, FilesIn(server.Games));

        Assert.Equal(id, Assert.Single((await ScanAsync(admin)).Games).Id);
        Assert.Equal(expected, FilesIn(server.Games));
        Assert.Equal(2, (await PageAsync(admin, id)).Pictures.Count);
    }

    [Fact]
    public async Task When_nothing_can_be_written_everything_else_works()
    {
        await using var server = new TestServer(web: Web());
        var folder = Directory.CreateDirectory(Path.Join(server.Games, "Portal")).FullName;
        // Rights would not stop the tests if they run as root. A folder of the same name stops everyone.
        var obstacle = Directory.CreateDirectory(Path.Join(folder, "cover.jpg"));
        var admin = await server.CreateAdminAsync();
        var library = await ScanAsync(admin);
        Assert.Contains("schreiben", library.CoverProblem);
        var game = Assert.Single(library.Games);
        Assert.NotNull(game.Cover);
        await admin.PutAsJsonAsync($"/api/games/{game.Id}/edition", new EditionChange("Gold"), Ct);

        Assert.DoesNotContain(Directory.GetFiles(folder), f => f.EndsWith(".tmp"));

        obstacle.Delete();
        library = await ScanAsync(admin);
        Assert.Null(library.CoverProblem);
        Assert.Equal("Gold", XDocument.Load(Path.Join(folder, "game.nfo")).Root!.Element("edition")!.Value);
    }

    [Fact]
    public async Task A_damaged_database_is_replaced_by_the_newest_backup()
    {
        var root = Directory.CreateTempSubdirectory("archieve-backup-").FullName;
        var (database, folder, clock) = (Path.Join(root, "archieve.db"), Path.Join(root, "backups"), new TestClock());
        var backups = new Backups(database, folder, clock, NullLogger<Backups>.Instance);
        void Run(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // Nothing to restore in a new installation.
        Assert.False(Backups.RestoreIfNeeded(database, folder, NullLogger.Instance));
        Run("PRAGMA journal_mode=WAL; CREATE TABLE Users (Name TEXT)");
        backups.Save();
        Assert.Empty(Directory.GetFiles(folder));
        for (var day = 0; day < 10; day++)
        {
            Run($"INSERT INTO Users VALUES ('{day}')");
            backups.Save();
            backups.Save();
            clock.Advance(TimeSpan.FromDays(1));
        }
        Assert.Equal(7, Directory.GetFiles(folder).Length);
        Assert.False(Backups.RestoreIfNeeded(database, folder, NullLogger.Instance));

        await File.WriteAllTextAsync(database, new string('x', 5000), Ct);
        // The newest copy is broken as well.
        await File.WriteAllTextAsync(Directory.GetFiles(folder).Max()!, "kaputt", Ct);
        Assert.True(Backups.RestoreIfNeeded(database, folder, NullLogger.Instance));
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Users";
            Assert.Equal(9L, command.ExecuteScalar());
        }
        Assert.True(File.Exists(database + ".damaged"));
        Directory.Delete(root, recursive: true);
    }
}
