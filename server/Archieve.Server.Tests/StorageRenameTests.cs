using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

// Renaming what a check has found.
public partial class StorageTests
{
    private static readonly StorageRules Names = new("any", false, 30, null);

    private static RenameItem Item(Guid id, string kind, params (string Current, string Target)[] names) =>
        new(id, kind, [.. names.Select(n => new RenameName(n.Current, n.Target))]);

    private static RenameItem Folder(Guid id, string current, string target) => Item(id, "folder", (current, target));

    private static async Task<RenameResult> RenameAsync(HttpClient admin, params RenameItem[] items)
    {
        var response = await admin.PostAsJsonAsync($"{Url}/rename", new RenameRequest([.. items]), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RenameResult>(Ct))!;
    }

    private static async Task<RenameResult> UndoAsync(HttpClient admin, Guid? undoId)
    {
        var response = await admin.PostAsync($"{Url}/rename/{undoId}/undo", null, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RenameResult>(Ct))!;
    }

    private static async Task<GameContent> VersionsAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<GameContent>($"/api/games/{id}/versions?all=true", Ct))!;

    private static async Task<List<(string? Version, string System, bool IsOffered, string Formerly)>> ListAsync(
        HttpClient admin, Guid id) =>
        [.. (await VersionsAsync(admin, id)).Versions
            .Select(v => (v.Version, v.System, v.IsOffered, string.Join(',', v.Formerly)))];

    private static async Task OrderAsync(HttpClient admin, Guid id, params string[] order) =>
        (await admin.PutAsJsonAsync($"/api/games/{id}/versions/order", new VersionOrderChange([.. order]), Ct))
            .EnsureSuccessStatusCode();

    private static async Task HideAsync(HttpClient admin, Guid id, params (string System, string Version)[] hidden) =>
        (await admin.PutAsJsonAsync($"/api/games/{id}/versions/hidden",
            new HiddenVersionsChange([.. hidden.Select(h => new HiddenVersion(h.System, h.Version))]), Ct))
            .EnsureSuccessStatusCode();

    /// <summary>Every file below a folder with content and time, by its path in there.</summary>
    private static List<(string, string, DateTime)> FilesIn(string path) =>
        [.. new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => f.Name != "game.nfo")
            .Select(f => (Path.GetRelativePath(path, f.FullName), Convert.ToHexString(File.ReadAllBytes(f.FullName)), f.LastWriteTimeUtc))
            .OrderBy(f => f.Item1, StringComparer.Ordinal)];

    private static async Task<List<(Guid, string, string?, int?, string?)>> LibraryAsync(HttpClient admin) =>
        [.. (await TestServer.AllGamesAsync(admin)).Games.OrderBy(g => g.Id)
            .Select(g => (g.Id, g.Title, g.Edition, g.Year, g.Cover))];

    // A copy of the games folder on a server that knows nothing about it.
    private static void CopyGames(TestServer from, TestServer to)
    {
        foreach (var file in new DirectoryInfo(from.Games).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var target = Path.Join(to.Games, Path.GetRelativePath(from.Games, file.FullName));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            file.CopyTo(target);
        }
    }

    [Theory]
    [InlineData("{Titel} [{Edition}] ({Jahr})", "Nordlicht [Gold] (2019)", "Hafen (2001)")]
    [InlineData("{Jahr} - {Titel}", "2019 - Nordlicht", "2001 - Hafen")]
    public async Task Folders_are_renamed_and_the_games_stay_the_same(string pattern, string nordlicht, string hafen)
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht_(2019)/v1.zip");
        Put(server, "Nordlicht_(2019)/cover.jpg", FakeWeb.Picture);
        var more = Directory.CreateDirectory(Path.Join(server.MoreGames, "platte", "Hafen__(2001)")).FullName;
        await File.WriteAllTextAsync(Path.Join(more, "v2.zip"), "x", Ct);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var first = await IdAsync(admin, "Nordlicht_(2019)");
        var second = await IdAsync(admin, "platte/Hafen__(2001)");
        await AssignAsync(admin, first, "Gold");
        await AssignAsync(admin, second);
        await TestServer.WaitForBackgroundAsync(admin);
        var before = await LibraryAsync(admin);
        var files = FilesIn(Path.Join(server.Games, "Nordlicht_(2019)"));
        var rules = Names with { FolderPattern = pattern };
        Assert.Equal(2, (await CheckAsync(admin, rules)).Findings.Count);

        var result = await RenameAsync(
            admin, Folder(first, "Nordlicht_(2019)", nordlicht), Folder(second, "Hafen__(2001)", hafen));

        Assert.Empty(result.Failed);
        Assert.Equal(2, result.Renamed.Count);
        Assert.Empty(result.Report.Findings);
        Assert.Equal(files, FilesIn(Path.Join(server.Games, nordlicht)));
        Assert.True(File.Exists(Path.Join(server.MoreGames, "platte", hafen, "v2.zip")));
        Assert.Equal(new[] { "platte/" + hafen, nordlicht }.Order(), (await TestServer.ManageAsync(admin)).Games.Select(g => g.Folder).Order());
        await ScanAsync(admin);
        Assert.Equal(before, await LibraryAsync(admin));
        Assert.Empty((await WaitAsync(admin)).Findings);

        // "game.nfo" alone says which game it is.
        await using var fresh = new TestServer();
        CopyGames(server, fresh);
        var other = await fresh.CreateAdminAsync();
        await ScanAsync(other);
        var found = Assert.Single(await LibraryAsync(other));
        var kept = before.Single(g => g.Item1 == first);
        Assert.Equal((kept.Item1, kept.Item2, kept.Item3, kept.Item4), (found.Item1, found.Item2, found.Item3, found.Item4));

        var undone = await UndoAsync(admin, result.UndoId);

        Assert.Empty(undone.Failed);
        Assert.Null(undone.UndoId);
        Assert.Contains(undone.Renamed, r => r.Names is [var n] && n.Current == nordlicht && n.Target == "Nordlicht_(2019)");
        Assert.Equal(files, FilesIn(Path.Join(server.Games, "Nordlicht_(2019)")));
        Assert.True(Directory.Exists(more));
        await ScanAsync(admin);
        Assert.Equal(before, await LibraryAsync(admin));
        var again = await admin.PostAsync($"{Url}/rename/{result.UndoId}/undo", null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task Renamed_versions_keep_what_was_said_about_them_and_their_former_names()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/1.0.zip", day: 1);
        Put(server, "Nordlicht/1.0-to-1.1.zip", day: 2);
        // Read as a complete version "1.1 to 1.2" for now.
        Put(server, "Nordlicht/1.1 to 1.2.zip", day: 2);
        Put(server, "Nordlicht/Version 2/spiel.exe", day: 3);
        Put(server, "Nordlicht/v3.2 Linux.zip", day: 4);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var id = await IdAsync(admin, "Nordlicht");
        await OrderAsync(admin, id, "1.0", "1.1 to 1.2", "Version 2", "1.1", "v3.2 Linux");
        await HideAsync(admin, id, ("windows", "1.1"), ("windows", "v3.2 Linux"));
        var before = await VersionsAsync(admin, id);
        var files = FilesIn(Path.Join(server.Games, "Nordlicht"));
        await CheckAsync(admin, Names);

        // One of a chain alone would break it.
        var broken = await RenameAsync(admin, Item(id, "name", ("1.0.zip", "v1.0.zip")));
        Assert.Contains("1.1", Assert.Single(broken.Failed).Message);
        Assert.Null(broken.UndoId);
        Assert.Equal(files, FilesIn(Path.Join(server.Games, "Nordlicht")));

        var result = await RenameAsync(admin, Item(
            id, "name", ("1.0.zip", "v1.0.zip"), ("1.0-to-1.1.zip", "v1.0-to-v1.1.zip"),
            ("1.1 to 1.2.zip", "v1.1-to-v1.2.zip"), ("Version 2", "v2"),
            ("v3.2 Linux.zip", "v3.2-linux.zip")));

        Assert.Empty(result.Failed);
        Assert.Empty(result.Report.Findings);
        Assert.Equal(
            [
                ("v1.0", "windows", true, "1.0"), ("v1.2", "windows", true, ""), ("v2", "windows", true, "Version 2"),
                ("v1.1", "windows", false, "1.1"),
                // Still hidden, but for another system it is another version to those who have it installed.
                ("v3.2", "linux", false, ""),
            ],
            await ListAsync(admin, id));
        Assert.True((await VersionsAsync(admin, id)).IsSortedByHand);
        var nfo = await File.ReadAllTextAsync(Path.Join(server.Games, "Nordlicht", "game.nfo"), Ct);
        Assert.Contains("""<version system="windows" old="1.0">v1.0</version>""", nfo);

        await using var fresh = new TestServer();
        CopyGames(server, fresh);
        var other = await fresh.CreateAdminAsync();
        await ScanAsync(other);
        Assert.Equal(await ListAsync(admin, id), await ListAsync(other, id));

        var undone = await UndoAsync(admin, result.UndoId);

        Assert.Empty(undone.Failed);
        Assert.Equal(files, FilesIn(Path.Join(server.Games, "Nordlicht")));
        var after = await VersionsAsync(admin, id);
        Assert.Equal(before.Versions.Select(v => (v.Version, v.System, v.IsOffered)), after.Versions.Select(v => (v.Version, v.System, v.IsOffered)));
        // Who installed it under the new name keeps it too.
        Assert.Equal(["v1.0"], after.Versions.Single(v => v.Version == "1.0").Formerly);
    }

    [Fact]
    public async Task A_version_that_was_there_already_keeps_its_own_state()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/1.4.7z");
        Put(server, "Nordlicht/v1.4.zip");
        Put(server, "Hafen/1.4.7z");
        Put(server, "Hafen/1.4 Linux.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var first = await IdAsync(admin, "Nordlicht");
        var second = await IdAsync(admin, "Hafen");
        await HideAsync(admin, first, ("windows", "1.4"));
        await HideAsync(admin, second, ("windows", "1.4"));
        await CheckAsync(admin, Names);

        var result = await RenameAsync(
            admin, Item(first, "name", ("1.4.7z", "v1.4.7z")), Item(second, "name", ("1.4.7z", "v1.4.7z")));

        Assert.Empty(result.Failed);
        Assert.Equal([("v1.4", "windows", true, "1.4")], await ListAsync(admin, first));
        // "1.4 Linux" is still to be renamed, and what was hidden for Windows is hidden under its new name.
        Assert.Equal(
            [("v1.4", "windows", false, "1.4"), ("1.4 Linux", "windows", true, "")],
            (await ListAsync(admin, second)).OrderBy(v => v.IsOffered));
    }

    [Fact]
    public async Task What_is_taken_or_no_longer_proposed_is_not_renamed()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/1.0.zip");
        Put(server, "Nordlicht/2.0.zip");
        Put(server, "Zwilling_A/v1.zip");
        Put(server, "Zwilling__A/v1.zip");
        Put(server, "Insel_/v1.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var id = await IdAsync(admin, "Nordlicht");
        var twin = await IdAsync(admin, "Zwilling_A");
        var island = await IdAsync(admin, "Insel_");
        foreach (var game in new[] { twin, await IdAsync(admin, "Zwilling__A"), island })
            await AssignAsync(admin, game);
        await CheckAsync(admin, StorageSettings.Defaults);
        // After the check.
        Put(server, "Nordlicht/V1.0.zip");
        Directory.CreateDirectory(Path.Join(server.Games, "INSEL"));

        var result = await RenameAsync(
            admin, Item(id, "name", ("1.0.zip", "v1.0.zip")), Item(id, "name", ("2.0.zip", "v3.0.zip")),
            Folder(twin, "Zwilling_A", "Zwilling A"), Folder(island, "Insel_", "Insel"), Folder(island, "Insel_", "Anders"),
            Folder(Guid.NewGuid(), "a", "b"));

        Assert.Empty(result.Renamed);
        Assert.Null(result.UndoId);
        Assert.Equal(6, result.Failed.Count);
        Assert.All(result.Failed, f => Assert.NotEmpty(f.Message));
        Assert.True(File.Exists(Path.Join(server.Games, "Nordlicht", "2.0.zip")));
        Assert.True(Directory.Exists(Path.Join(server.Games, "Insel_")));
        Assert.True(Directory.Exists(Path.Join(server.Games, "Zwilling_A")));
    }

    [Fact]
    public async Task Names_of_one_game_are_renamed_all_or_not_at_all()
    {
        await using var server = new TestServer();
        // With the "v" in front, the second name is longer than a file system takes.
        var tooLong = "2." + new string('0', 249) + ".zip";
        Put(server, "Nordlicht/1.0.zip");
        Put(server, "Nordlicht/" + tooLong);
        Put(server, "Hafen/1.0.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var id = await IdAsync(admin, "Nordlicht");
        var other = await IdAsync(admin, "Hafen");
        await HideAsync(admin, id, ("windows", "1.0"));
        await CheckAsync(admin, Names);
        var files = FilesIn(Path.Join(server.Games, "Nordlicht"));

        var result = await RenameAsync(
            admin, Item(id, "name", ("1.0.zip", "v1.0.zip"), (tooLong, "v" + tooLong)),
            Item(other, "name", ("1.0.zip", "v1.0.zip")));

        Assert.Equal("Hafen", Assert.Single(result.Renamed).Title);
        Assert.Contains("1654", Assert.Single(result.Failed).Message);
        Assert.Equal(files, FilesIn(Path.Join(server.Games, "Nordlicht")));
        Assert.Equal([("1.0", false), ("2." + new string('0', 249), true)],
            (await VersionsAsync(admin, id)).Versions.Select(v => (v.Version!, v.IsOffered)).Order());
        Assert.Equal(2, result.Report.Findings.Count);
    }

    [Fact]
    public async Task A_folder_whose_game_nfo_is_not_ours_stays()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht_(2019)/v1.zip");
        Put(server, "Nordlicht_(2019)/game.nfo", Text("von einem anderen Programm"));
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        var id = await IdAsync(admin, "Nordlicht_(2019)");
        await AssignAsync(admin, id);
        await CheckAsync(admin, StorageSettings.Defaults);

        var result = await RenameAsync(admin, Folder(id, "Nordlicht_(2019)", "Nordlicht (2019)"));

        Assert.Contains("game.nfo", Assert.Single(result.Failed).Message);
        Assert.True(Directory.Exists(Path.Join(server.Games, "Nordlicht_(2019)")));
        Assert.Equal("von einem anderen Programm", await File.ReadAllTextAsync(Path.Join(server.Games, "Nordlicht_(2019)", "game.nfo"), Ct));
    }

    [Fact]
    public async Task Renaming_is_for_admins_checks_its_input_and_waits_for_a_scan()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        var request = new RenameRequest([Folder(Guid.NewGuid(), "a", "b")]);
        var undo = $"{Url}/rename/{Guid.NewGuid()}/undo";

        foreach (var (client, status) in new[] { (member, HttpStatusCode.Forbidden), (server.CreateClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(status, (await client.PostAsJsonAsync($"{Url}/rename", request, Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsync(undo, null, Ct)).StatusCode);
        }
        var item = request.Items![0]!;
        foreach (var items in new List<RenameItem?>?[]
        {
            null, [], [null], [.. Enumerable.Repeat(item, 201)], [item with { Kind = "update" }], [item with { Names = null }],
            [item with { Names = [null] }], [item with { Names = [new("a", null)] }], [item with { Names = [new("", "b")] }],
            [Item(item.GameId, "folder", ("a", "b"), ("c", "d"))], [Item(item.GameId, "name", ("a", "b"), ("a", "c"))],
        })
        {
            var response = await admin.PostAsJsonAsync($"{Url}/rename", new RenameRequest(items), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("detail", await response.Content.ReadAsStringAsync(Ct));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(undo, null, Ct)).StatusCode);

        using (server.Services.GetRequiredService<LibraryScanner>().Hold())
        {
            var response = await admin.PostAsJsonAsync($"{Url}/rename", request, Ct);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("liest gerade", await response.Content.ReadAsStringAsync(Ct));
        }
    }
}
