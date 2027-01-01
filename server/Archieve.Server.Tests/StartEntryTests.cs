using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Xml.Linq;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Archieve.Server.Tests;

public class StartEntryTests
{
    private const string BeforeEntries = "20270101111711_Zuordnung";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A game "Empire Earth" with these files in its folder.</summary>
    private static async Task<(HttpClient Admin, Guid Id)> AddGameAsync(TestServer server, params (string Name, byte[] Content)[] files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(server.Games, "Empire Earth")).FullName;
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (name, content) in files)
        {
            var file = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, content, Ct);
            File.SetLastWriteTimeUtc(file, day = day.AddDays(1));
        }
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        return (admin, Assert.Single((await TestServer.WaitForBackgroundAsync(admin)).Games).Id);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, string system, params StartEntryChange?[] entries) =>
        client.PutAsJsonAsync($"/api/games/{id}/start-files/{system}", new StartEntriesChange([.. entries]), Ct);

    private static async Task<GamePage> PageAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!;

    private static byte[] Zip(params string[] names)
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create))
            foreach (var name in names)
                zip.CreateEntry(name);
        return content.ToArray();
    }

    private static byte[] Fixture() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "programs.7z"));

    private static byte[] Text(string text = "x") => Encoding.UTF8.GetBytes(text);

    private static async Task<StartCandidateList> CandidatesAsync(HttpClient client, Guid id, string system = "windows") =>
        (await client.GetFromJsonAsync<StartCandidateList>($"/api/games/{id}/start-files/{system}/candidates", Ct))!;

    [Fact]
    public async Task Several_entries_keep_their_order_names_and_arguments()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server);
        await PutAsync(admin, id, "linux", new StartEntryChange("start.sh"));
        var response = await PutAsync(admin, id, "windows",
            new(" Empire Earth.exe ", "  ", ""),
            new(@"AOC\EE-AOC.exe", " The Art of Conquest ", " -window \"a b\" "),
            new("Editor.exe", "Karteneditor <ä>"));
        response.EnsureSuccessStatusCode();

        StartEntry[] expected =
        [
            new("windows", "Empire Earth.exe"),
            new("windows", "AOC/EE-AOC.exe", "The Art of Conquest", "-window \"a b\""),
            new("windows", "Editor.exe", "Karteneditor <ä>"),
            new("linux", "start.sh"),
        ];
        Assert.Equal(expected, (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!.StartEntries);
        var page = await PageAsync(admin, id);
        Assert.Equal(expected, page.StartEntries);
        Assert.Equal(new StartFiles("Empire Earth.exe", "start.sh", null), page.StartFiles);

        var start = XDocument.Load(Path.Combine(server.Games, "Empire Earth", "game.nfo")).Root!.Element("startfiles")!;
        Assert.Equal(
            ["Empire Earth.exe", "AOC/EE-AOC.exe", "Editor.exe"], start.Elements("windows").Select(e => e.Value));
        var expansion = start.Elements("windows").ElementAt(1);
        Assert.Equal(("The Art of Conquest", "-window \"a b\""), (expansion.Attribute("name")!.Value, expansion.Attribute("arguments")!.Value));
        Assert.Empty(start.Elements("windows").First().Attributes());
        Assert.Equal("", Assert.Single(start.Elements("mac")).Value);

        // People read the file, so entries do not end up side by side.
        await PutAsync(admin, id, "windows", new StartEntryChange("b.exe"), new StartEntryChange("a.exe"));
        await PutAsync(admin, id, "windows", new StartEntryChange("a.exe"), new StartEntryChange("b.exe"), new StartEntryChange("c.exe"));
        var lines = await File.ReadAllLinesAsync(Path.Combine(server.Games, "Empire Earth", "game.nfo"), Ct);
        Assert.Equal(
            ["    <windows>a.exe</windows>", "    <windows>b.exe</windows>", "    <windows>c.exe</windows>", "    <linux>start.sh</linux>", "    <mac />"],
            lines.SkipWhile(l => !l.Contains("<startfiles>")).Skip(1).TakeWhile(l => !l.Contains("</startfiles>")));

        // An empty list removes the system and leaves the others.
        await PutAsync(admin, id, "windows");
        Assert.Equal([new("linux", "start.sh")], (await PageAsync(admin, id)).StartEntries);
        start = XDocument.Load(Path.Combine(server.Games, "Empire Earth", "game.nfo")).Root!.Element("startfiles")!;
        Assert.Equal("", Assert.Single(start.Elements("windows")).Value);
    }

    [Fact]
    public async Task Entries_have_limits()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server);
        var most = Enumerable.Range(0, 50).Select(i => new StartEntryChange($"{i}.exe")).ToArray();
        (await PutAsync(admin, id, "windows", most)).EnsureSuccessStatusCode();
        (await PutAsync(admin, id, "linux", new StartEntryChange("a", new('n', 60), new('a', 1000)))).EnsureSuccessStatusCode();

        StartEntryChange?[][] bad =
        [
            [.. most, new("50.exe")],
            [new("a", new('n', 61))],
            [new("a", "a\u0001b")],
            [new("a", Arguments: new('a', 1001))],
            [new("a", Arguments: "-a\n-b")],
            [new(null, "Ohne Pfad")],
            [null],
        ];
        foreach (var entries in bad)
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, id, "windows", entries)).StatusCode);
        foreach (var body in new[] { "{}", """{"entries":null}""", "null" })
        {
            var content = new StringContent(body, Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync($"/api/games/{id}/start-files/windows", content, Ct)).StatusCode);
        }
        Assert.Equal(51, (await PageAsync(admin, id)).StartEntries.Count);
    }

    [Fact]
    public async Task Entries_in_the_folder_count_if_they_are_allowed()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server);
        await PutAsync(admin, id, "windows", new StartEntryChange("old.exe"));
        var nfo = Path.Combine(server.Games, "Empire Earth", "game.nfo");

        async Task<List<StartEntry>> EditAsync(string startfiles)
        {
            var document = XDocument.Load(nfo);
            document.Root!.Element("startfiles")!.ReplaceWith(XElement.Parse($"<startfiles>{startfiles}</startfiles>"));
            document.Save(nfo);
            (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
            await TestServer.WaitForBackgroundAsync(admin);
            return (await PageAsync(admin, id)).StartEntries;
        }

        // The format of before, with one element per system.
        Assert.Equal(
            [new("windows", "Game.exe"), new("linux", "game.sh")],
            await EditAsync("<windows>Game.exe</windows><linux>game.sh</linux><mac />"));

        // Invalid elements are left out, a long name is cut.
        var mixed = await EditAsync($"""
            <windows name="  Das   Spiel  " arguments=" ">Bin\Game.exe</windows>
            <windows>../x.exe</windows>
            <windows arguments="a&#10;b">b.exe</windows>
            <windows arguments="{new string('a', 1001)}">c.exe</windows>
            <windows />
            <android>game.apk</android>
            <windows name="{new string('n', 70)}" arguments="-x">AOC/EE-AOC.exe</windows>
            <linux />
            """);
        Assert.Equal(
            [new("windows", "Bin/Game.exe", "Das Spiel"), new("windows", "AOC/EE-AOC.exe", new('n', 60), "-x")], mixed);

        // Only invalid ones say nothing, and a system without elements neither.
        Assert.Equal(mixed, await EditAsync("<windows>../x.exe</windows><windows>C:\\a.exe</windows>"));

        // Writing replaces the elements where they are and keeps the others.
        await PutAsync(admin, id, "windows", new("a.exe"), new("b.exe"));
        await EditAsync("<windows>a.exe</windows><android>game.apk</android><windows>b.exe</windows>");
        await PutAsync(admin, id, "windows", new("c.exe"), new("d.exe"));
        Assert.Equal(
            [("windows", "c.exe"), ("windows", "d.exe"), ("android", "game.apk"), ("linux", ""), ("mac", "")],
            XDocument.Load(nfo).Root!.Element("startfiles")!.Elements().Select(e => (e.Name.LocalName, e.Value)));

        Assert.Empty(await EditAsync("<windows /><windows>  </windows>"));
    }

    [Fact]
    public async Task Entries_survive_the_loss_of_the_database()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server);
        await PutAsync(admin, id, "windows", new("a.exe", "Spiel"), new("b.exe", "Editor", "-e \"x\""));
        var entries = (await PageAsync(admin, id)).StartEntries;

        await using var second = new TestServer();
        Directory.Move(Path.Combine(server.Games, "Empire Earth"), Path.Combine(second.Games, "Empire Earth"));
        var admin2 = await second.CreateAdminAsync();
        (await admin2.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin2);
        Assert.Equal(entries, (await PageAsync(admin2, id)).StartEntries);
    }

    private static ArchieveDb Database(string file) =>
        new(new DbContextOptionsBuilder<ArchieveDb>().UseSqlite($"Data Source={file};Pooling=False").Options);

    private static async Task InsertOldGameAsync(ArchieveDb db, Guid id, string? windows, string? linux, string? mac)
    {
        await db.GetService<IMigrator>().MigrateAsync(BeforeEntries, Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Games (Id, Title, Folder, Size, IsGog, AddedAt, IsMissing, PictureCount, ReloadRequested,
                ReplacePictures, WritingRequested, StartFileWindows, StartFileLinux, StartFileMac)
            VALUES ({id}, 'Alt', 'Alt', 0, 0, '2026-01-01 00:00:00', 0, 0, 0, 0, 0, {windows}, {linux}, {mac})
            """, Ct);
    }

    [Fact]
    public async Task Start_files_of_an_older_database_become_entries()
    {
        const string windows = "Spiele's \"Ordner\"/Über.exe";
        await using var server = new TestServer();
        var id = Guid.CreateVersion7();
        Directory.CreateDirectory(Path.Combine(server.Games, "Alt"));
        await using (var db = Database(Path.Combine(server.Data, "archieve.db")))
            await InsertOldGameAsync(db, id, windows, null, "A.app/Contents/MacOS/A");

        var admin = await server.CreateAdminAsync();
        var page = await PageAsync(admin, id);
        Assert.Equal([new("windows", windows), new("mac", "A.app/Contents/MacOS/A")], page.StartEntries);
        Assert.Equal(new StartFiles(windows, null, "A.app/Contents/MacOS/A"), page.StartFiles);
    }

    [Fact]
    public async Task Going_back_keeps_the_first_entry_of_each_system()
    {
        var folder = Directory.CreateTempSubdirectory("archieve-migration-").FullName;
        await using (var db = Database(Path.Combine(folder, "archieve.db")))
        {
            await InsertOldGameAsync(db, Guid.CreateVersion7(), null, null, null);
            await db.Database.MigrateAsync(Ct);
            var game = await db.Games.SingleAsync(Ct);
            Assert.Empty(game.StartEntries);
            game.StartEntries = [new("linux", "ü.sh", "Eins"), new("windows", "a.exe"), new("linux", "b.sh")];
            await db.SaveChangesAsync(Ct);

            await db.GetService<IMigrator>().MigrateAsync(BeforeEntries, Ct);
            var values = await db.Database.SqlQueryRaw<string>(
                "SELECT StartFileWindows || '|' || StartFileLinux || '|' || coalesce(StartFileMac, '-') AS Value FROM Games")
                .ToListAsync(Ct);
            Assert.Equal("a.exe|ü.sh|-", Assert.Single(values));
        }
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public async Task Candidates_come_from_the_newest_version_and_its_updates()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server,
            ("v0.9.zip", Zip("Alt.exe")),
            ("v1.0.zip", Zip("Empire Earth.exe", "AOC/EE-AOC.exe", "unins000.exe", "data/", "readme.txt", "../x.exe", "/abs.exe")),
            ("v1.0-to-v1.1.zip", Zip("empire earth.exe", @"Tools\Editor.exe", "_CommonRedist/vcredist_x86.exe", "Support/a.exe")),
            ("v1.0-linux.zip", Zip("start.sh", "bin/game.x86_64", "game.AppImage", "game.exe", "lib.so")),
            ("v1.0-mac.zip", Zip("EE.app/Contents/MacOS/EE", "EE.app/Contents/Info.plist", "EE.app/Contents/MacOS/x/y", "tool")));

        var list = await CandidatesAsync(admin, id);
        Assert.True(list.IsComplete);
        Assert.Equal(
            [
                new("empire earth.exe", false), new("AOC/EE-AOC.exe", false), new("Tools/Editor.exe", false),
                new("unins000.exe", true), new("_CommonRedist/vcredist_x86.exe", true), new("Support/a.exe", true),
            ],
            list.Files);
        Assert.Equal(
            ["game.AppImage", "start.sh", "bin/game.x86_64"], (await CandidatesAsync(admin, id, "linux")).Files.Select(f => f.Path));
        Assert.Equal(["EE.app/Contents/MacOS/EE"], (await CandidatesAsync(admin, id, "mac")).Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Candidates_come_from_7z_archives_and_a_broken_one_is_told()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.7z", Fixture()));

        var list = await CandidatesAsync(admin, id);
        Assert.True(list.IsComplete);
        Assert.Equal(
            [
                new("Empire Earth.exe", false), new("AOC/EE-AOC.exe", false),
                new("unins000.exe", true), new("_CommonRedist/vcredist_x86.exe", true),
            ],
            list.Files);
        Assert.Equal(new StartCandidateList([], true).Files, (await CandidatesAsync(admin, id, "linux")).Files);

        var archive = Path.Combine(server.Games, "Empire Earth", "v1.0.7z");
        foreach (var broken in new[] { Text("spiel"), Fixture()[..^20], [] })
        {
            await File.WriteAllBytesAsync(archive, broken, Ct);
            var answer = await CandidatesAsync(admin, id);
            Assert.False(answer.IsComplete);
            Assert.Empty(answer.Files);
        }
    }

    [Fact]
    public async Task Candidates_come_from_folders_and_from_a_game_without_versions()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server,
            ("v1.0/Empire Earth.exe", Text()), ("v1.0/Redist/setup.exe", Text()), ("v1.1-linux/run.sh", Text()));
        var list = await CandidatesAsync(admin, id);
        Assert.Equal([new("Empire Earth.exe", false), new("Redist/setup.exe", true)], list.Files);
        Assert.Empty((await CandidatesAsync(admin, id, "mac")).Files);

        // Without version folders, the files lie directly in the game's folder.
        var folder = Path.Combine(server.Games, "Empire Earth");
        Directory.Delete(Path.Combine(folder, "v1.0"), recursive: true);
        Directory.Delete(Path.Combine(folder, "v1.1-linux"), recursive: true);
        Directory.CreateDirectory(Path.Combine(folder, "bin"));
        await File.WriteAllTextAsync(Path.Combine(folder, "bin", "Game.exe"), "x", Ct);
        Assert.Equal([new("bin/Game.exe", false)], (await CandidatesAsync(admin, id)).Files);

        Directory.Delete(folder, recursive: true);
        Assert.Equal(
            HttpStatusCode.Conflict, (await admin.GetAsync($"/api/games/{id}/start-files/windows/candidates", Ct)).StatusCode);
    }

    [Fact]
    public async Task Only_admins_see_candidates_of_games_and_systems_that_exist()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, ("v1.0.zip", Zip("a.exe")));
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        var url = $"/api/games/{id}/start-files/windows/candidates";

        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(url, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync(url, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{id}/start-files/amiga/candidates", Ct)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{Guid.NewGuid()}/start-files/windows/candidates", Ct)).StatusCode);
    }
}
