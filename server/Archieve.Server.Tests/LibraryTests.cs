using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

public class LibraryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AddGame(TestServer server, string folder, int size = 10)
    {
        var path = Path.Combine(server.Games, folder, "daten");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "setup.exe"), new byte[size]);
    }

    private static async Task<ScanResult> ScanAsync(HttpClient admin)
    {
        var response = await admin.PostAsync("/api/library/scan", null, Ct);
        response.EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
        return (await response.Content.ReadFromJsonAsync<ScanResult>(Ct))!;
    }

    private static async Task<List<GameInfo>> GamesAsync(HttpClient client) =>
        (await TestServer.AllGamesAsync(client)).Games;

    /// <summary>What the library shows.</summary>
    private static async Task<List<GameInfo>> ReadyAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games;

    [Fact]
    public async Task Scan_turns_each_subfolder_into_a_game_for_everyone()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        AddGame(server, "Die_Säulen_der_Erde", 1234);
        AddGame(server, "Anno 1404");
        // A version, so that the games can be released.
        foreach (var folder in new[] { "Die_Säulen_der_Erde", "Anno 1404" })
            File.WriteAllBytes(Path.Combine(server.Games, folder, "v1.0.zip"), []);
        AddGame(server, ".versteckt");
        AddGame(server, "@eaDir");
        File.WriteAllText(Path.Combine(server.Games, "liesmich.txt"), "kein Spiel");

        Assert.Empty(await ReadyAsync(member));
        Assert.Equal(new ScanResult(2, 0, 2), await ScanAsync(admin));
        Assert.Empty(await ReadyAsync(member));

        foreach (var game in await GamesAsync(admin))
        {
            var none = await admin.PutAsJsonAsync($"/api/games/{game.Id}/match", new MatchChange(null, "none"), Ct);
            none.EnsureSuccessStatusCode();
            await TestServer.ReleaseAsync(admin, game.Id);
        }
        var games = (await ReadyAsync(member)).OrderBy(g => g.Title).ToList();
        Assert.Equal(["Anno 1404", "Die Säulen der Erde"], games.Select(g => g.Title));
        Assert.Equal(1234, games[1].Size);
    }

    [Theory]
    [InlineData(".ZIP")]
    [InlineData(".7z")]
    public async Task An_archive_is_a_game_and_takes_the_picture_next_to_it(string extension)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404");
        File.WriteAllBytes(Path.Combine(server.Games, $"Gothic_II_(Gold_Edition){extension}"), new byte[30]);
        File.WriteAllBytes(Path.Combine(server.Games, "gothic_ii_(gold_edition).jpg"), FakeWeb.Picture);
        File.WriteAllBytes(Path.Combine(server.Games, $"._Portal{extension}"), new byte[5]);

        Assert.Equal(new ScanResult(2, 0, 2), await ScanAsync(admin));
        var game = (await GamesAsync(admin)).Single(g => g.Title != "Anno 1404");
        Assert.Equal(("Gothic II", "Gold Edition", 30L), (game.Title, game.Edition, game.Size));
        Assert.Equal(FakeWeb.Picture, await admin.GetByteArrayAsync(game.Cover, Ct));

        Assert.Equal(new ScanResult(0, 0, 2), await ScanAsync(admin));
        File.Delete(Path.Combine(server.Games, $"Gothic_II_(Gold_Edition){extension}"));
        Assert.Equal(new ScanResult(0, 1, 1), await ScanAsync(admin));
    }

    [Fact]
    public async Task Scanning_again_updates_games_instead_of_adding_them_twice()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404", 10);
        await ScanAsync(admin);
        var before = Assert.Single(await GamesAsync(admin));

        AddGame(server, "Anno 1404", 20);
        Assert.Equal(new ScanResult(0, 0, 1), await ScanAsync(admin));
        Assert.Equal(before with { Size = 20 }, Assert.Single(await GamesAsync(admin)));
    }

    [Fact]
    public async Task A_missing_game_is_hidden_and_comes_back_as_the_same_game()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404");
        await ScanAsync(admin);
        var before = Assert.Single(await GamesAsync(admin));

        Directory.Delete(Path.Combine(server.Games, "Anno 1404"), recursive: true);
        Assert.Equal(new ScanResult(0, 1, 0), await ScanAsync(admin));
        Assert.Equal(new ScanResult(0, 0, 0), await ScanAsync(admin));
        Assert.Empty(await GamesAsync(admin));

        AddGame(server, "Anno 1404");
        Assert.Equal(new ScanResult(1, 0, 1), await ScanAsync(admin));
        Assert.Equal(before, Assert.Single(await GamesAsync(admin)));
    }

    [Fact]
    public async Task An_unreachable_folder_changes_nothing()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404");
        await ScanAsync(admin);

        Directory.Delete(server.Games, recursive: true);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/library/scan", null, Ct)).StatusCode);
        Assert.Single(await GamesAsync(admin));
    }

    [Fact]
    public async Task A_link_that_leads_in_circles_does_not_stop_the_scan()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404", 10);
        Directory.CreateSymbolicLink(Path.Combine(server.Games, "Anno 1404", "kreis"), server.Games);

        await ScanAsync(admin);
        Assert.Equal(10, Assert.Single(await GamesAsync(admin)).Size);
    }

    [Fact]
    public async Task An_edition_at_the_end_of_the_folder_name_is_recognised()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        string[] folders = ["Gothic_II_(Gold_Edition)", "Fallout 3 [GOTY]", "Doom (Version 2)", "(Gold Edition)", "Expedition (Expeditionen)"];
        foreach (var folder in folders)
            AddGame(server, folder);
        await ScanAsync(admin);

        Assert.Equal(
            [("(Gold Edition)", null), ("Doom (Version 2)", null), ("Expedition (Expeditionen)", null), ("Fallout 3", "GOTY"), ("Gothic II", "Gold Edition")],
            (await GamesAsync(admin)).Select(g => (g.Title, g.Edition)).OrderBy(g => g.Title, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Balatro (2024)", "Balatro", null, 2024)]
    [InlineData("Gothic II [Gold Edition] (2003)", "Gothic II", "Gold Edition", 2003)]
    [InlineData("Gothic II (2003) [Gold Edition]", "Gothic II", "Gold Edition", 2003)]
    [InlineData("Gothic [Remastered] (2026)", "Gothic", "Remastered", 2026)]
    [InlineData("Gothic [Remastered]", "Gothic [Remastered]", null, null)]
    [InlineData("Anno (1602) (1998)", "Anno (1602)", null, 1998)]
    [InlineData("Cyberpunk 2077", "Cyberpunk 2077", null, null)]
    [InlineData("(2024)", "(2024)", null, null)]
    [InlineData("Spiel [] (2024)", "Spiel []", null, 2024)]
    public async Task The_year_at_the_end_of_the_name_is_no_part_of_the_title(string folder, string title, string? edition, int? year)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, folder);
        AddGame(server, "_Redistributables");
        await ScanAsync(admin);

        var game = Assert.Single(await GamesAsync(admin));
        Assert.Equal((title, edition, year), (game.Title, game.Edition, game.Year));
    }

    [Fact]
    public async Task Names_from_an_earlier_version_are_corrected_but_the_edition_of_an_admin_stays()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Gothic II [Gold Edition] (2003)");
        AddGame(server, "Portal [Gold Edition] (2007)");
        await ScanAsync(admin);
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            foreach (var game in db.Games)
            {
                // The earlier version did not write it.
                File.Delete(Path.Combine(server.Games, game.Folder, "game.nfo"));
                game.NfoVersion = null;
                game.Edition = game.Title == "Portal" ? "Von Hand" : null;
                (game.Title, game.Year) = (game.Folder, null);
            }
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(new ScanResult(0, 0, 2), await ScanAsync(admin));
        Assert.Equal(
            [("Gothic II", "Gold Edition", 2003), ("Portal", "Von Hand", 2007)],
            (await GamesAsync(admin)).OrderBy(g => g.Title).Select(g => (g.Title, g.Edition, g.Year)));
    }

    [Fact]
    public async Task Admins_set_the_edition_and_a_scan_keeps_it()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Gothic II (Gold Edition)");
        await ScanAsync(admin);
        var url = $"/api/games/{Assert.Single(await GamesAsync(admin)).Id}/edition";

        var response = await admin.PutAsJsonAsync(url, new EditionChange(" Collector's Edition "), Ct);
        Assert.Equal("Collector's Edition", (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!.Edition);
        await ScanAsync(admin);
        Assert.Equal("Collector's Edition", Assert.Single(await GamesAsync(admin)).Edition);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(url, new EditionChange(new string('x', 61)), Ct)).StatusCode);
        (await admin.PutAsJsonAsync(url, new EditionChange("  "), Ct)).EnsureSuccessStatusCode();
        await ScanAsync(admin);
        Assert.Null(Assert.Single(await GamesAsync(admin)).Edition);

        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync(url, new EditionChange("Gold"), Ct)).StatusCode);
        var unknown = await admin.PutAsJsonAsync($"/api/games/{Guid.NewGuid()}/edition", new EditionChange("Gold"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Any_number_of_folders_can_hold_games()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        AddGame(server, "Anno 1404");
        // The same name in two folders is two games.
        var first = Directory.CreateDirectory(Path.Combine(server.MoreGames, "gog", "Anno 1404")).FullName;
        File.WriteAllBytes(Path.Combine(first, "v2.0.7z"), new byte[30]);
        var second = Directory.CreateDirectory(Path.Combine(server.MoreGames, "Alte Spiele")).FullName;
        File.WriteAllBytes(Path.Combine(second, "Gothic (2001).zip"), new byte[40]);
        Assert.Equal(new ScanResult(3, 0, 3), await ScanAsync(admin));
        Assert.Equal(new ScanResult(0, 0, 3), await ScanAsync(admin));

        foreach (var (size, package) in new[] { (30L, "v2.0.7z"), (40L, "Gothic (2001).zip") })
        {
            var id = (await GamesAsync(admin)).Single(g => g.Size == size).Id;
            var versions = await admin.GetFromJsonAsync<GameContent>($"/api/games/{id}/versions", Ct);
            Assert.Equal(package, Assert.Single(versions!.Packages).Name);
            var name = Uri.EscapeDataString(package);
            Assert.Equal(size, (await admin.GetByteArrayAsync($"/api/games/{id}/file?package={name}&path={name}", Ct)).Length);
        }

        Directory.Delete(second, recursive: true);
        Assert.Equal(new ScanResult(0, 1, 2), await ScanAsync(admin));
    }

    [Theory]
    [InlineData("setup_gothic_2_gold_2.7_(14553).exe", true)]
    [InlineData("Gothic II - Setup - v2.7_(64bit)_(14553).exe", true)]
    [InlineData("setup_gothic_2.0.0.12.exe", true)]
    [InlineData("daten/goggame-1207658718.info", true)]
    [InlineData("setup.exe", false)]
    [InlineData("v1.0.7z", false)]
    [InlineData("gog.txt", false)]
    public async Task Games_from_gog_are_recognised_by_their_files(string file, bool expected)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var path = Path.Combine(server.Games, "Gothic", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, new byte[10], Ct);
        Assert.Equal(expected, await IsGogAsync(admin));
    }

    [Theory]
    [InlineData("GOG Sp. z o.o.", false, true)]
    [InlineData("GOG Limited", true, true)]
    [InlineData("Andere GmbH", false, false)]
    public async Task A_setup_signed_by_gog_is_recognised(string signer, bool is64Bit, bool expected)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var program = new byte[2000];
        "MZ"u8.CopyTo(program);
        program[60] = 128;
        "PE"u8.CopyTo(program.AsSpan(128));
        BitConverter.TryWriteBytes(program.AsSpan(128 + 24), (ushort)(is64Bit ? 0x20b : 0x10b));
        var entry = 128 + 24 + (is64Bit ? 112 : 96) + 32;
        BitConverter.TryWriteBytes(program.AsSpan(entry), 1000);
        BitConverter.TryWriteBytes(program.AsSpan(entry + 4), 500);
        System.Text.Encoding.ASCII.GetBytes(signer).CopyTo(program, 1100);
        Directory.CreateDirectory(Path.Combine(server.Games, "Gothic"));
        await File.WriteAllBytesAsync(Path.Combine(server.Games, "Gothic", "Gothic Setup.exe"), program, Ct);
        Assert.Equal(expected, await IsGogAsync(admin));
    }

    [Fact]
    public async Task A_zip_of_an_installed_gog_game_is_recognised()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        await using (var zip = await ZipFile.OpenAsync(Path.Combine(server.Games, "Gothic.zip"), ZipArchiveMode.Create, Ct))
            zip.CreateEntry("Gothic/goggame-1207658718.info");
        Assert.True(await IsGogAsync(admin));
    }

    private static async Task<bool> IsGogAsync(HttpClient admin)
    {
        await ScanAsync(admin);
        var id = Assert.Single(await GamesAsync(admin)).Id;
        return (await admin.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!.IsGog;
    }

    [Fact]
    public async Task Strangers_do_not_see_the_games()
    {
        await using var server = new TestServer();
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync("/api/library", Ct)).StatusCode);
    }
}
