using System.Net;
using System.Net.Http.Json;
using System.Text;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Xunit;

namespace Archieve.Server.Tests;

/// <summary>The one exchange of the pictures from before SteamGridDB came first.</summary>
public class GridPictureTests
{
    private const string Grid = "www.steamgriddb.com";
    private const string Art = "shared.akamai.steamstatic.com/store_item_assets/steam/apps/1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Steam has "Alpha" with cover, banner and logo. SteamGridDB has nothing yet.
    private static FakeWeb Web() => new()
    {
        ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"}]}""",
        ["store.steampowered.com/api/appdetails"] = """{"1":{"success":true,"data":{"name":"Alpha"}}}""",
        [$"{Art}/library_600x900.jpg"] = "bild:cover",
        [$"{Art}/library_hero.jpg"] = "bild:banner",
        [$"{Art}/logo.png"] = "bild:logo",
    };

    private static void AddGrid(FakeWeb web, params string[] lists)
    {
        foreach (var list in lists.Length > 0 ? lists : ["grids", "heroes", "logos"])
        {
            var address = $"https://cdn2.steamgriddb.com/{list}.jpg";
            web[$"{Grid}/api/v2/{list}/steam/1"] = $$"""{"data":[{"id":9,"url":"{{address}}","thumb":"{{address}}"}]}""";
            web[$"cdn2.steamgriddb.com/{list}.jpg"] = $"bild:grid-{list}";
        }
    }

    // Over PictureStore.MaxBytes.
    private static readonly string TooLarge = "bild:" + new string('x', (int)PictureStore.MaxBytes + 1);

    // SteamGridDB lists several pictures of a kind, with these ids, each at its own address.
    private static void AddList(FakeWeb web, string list, params (int Id, string Page)[] images)
    {
        var data = images.Select(i =>
        {
            web[$"cdn2.steamgriddb.com/{list}-{i.Id}.jpg"] = i.Page;
            var address = $"https://cdn2.steamgriddb.com/{list}-{i.Id}.jpg";
            return $$"""{"id":{{i.Id}},"url":"{{address}}","thumb":"{{address}}"}""";
        });
        web[$"{Grid}/api/v2/{list}/steam/1"] = $$"""{"data":[{{string.Join(',', data)}}]}""";
    }

    // Real pictures of noise, which hardly compresses. Made once, because that takes a moment.
    private static readonly Lazy<byte[]> LargeBanner = new(() => Noise(alpha: null));
    private static readonly Lazy<byte[]> LargeLogo = new(() => Noise(alpha: 100));

    private static byte[] Noise(int? alpha)
    {
        using var noise = Image.Gaussnoise(8000, 2000, sigma: 60, mean: 128);
        using var grey = noise.Cast(Enums.BandFormat.Uchar);
        using var bands = alpha is { } value ? grey.Bandjoin(value) : grey.Copy();
        using var picture = bands.Copy(interpretation: Enums.Interpretation.Bw);
        var content = picture.PngsaveBuffer(compression: 1);
        Assert.True(content.Length > PictureStore.MaxBytes);
        return content;
    }

    private static IEnumerable<string> Paused(TestServer server) => server.Services.GetRequiredService<SourcePauses>().Paused;

    private static DetailsFetcher Fetcher(TestServer server) => server.Services.GetRequiredService<DetailsFetcher>();

    private static async Task RunAsync(TestServer server)
    {
        while (await Fetcher(server).FetchNextAsync(Ct))
        {
            // Until nothing is left to do.
        }
    }

    private static async Task<(HttpClient Admin, Guid Id)> LoadedAsync(TestServer server)
    {
        Directory.CreateDirectory(Path.Join(server.Games, "Alpha"));
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        var id = Assert.Single((await TestServer.WaitForBackgroundAsync(admin)).Games).Id;
        (await admin.PostAsync($"/api/games/{id}/details", null, Ct)).EnsureSuccessStatusCode();
        await RunAsync(server);
        Assert.Equal([":cover", ":banner", ":logo"], InFolder(server));
        return (admin, id);
    }

    private static async Task<Game> ChangeAsync(TestServer server, Action<Game>? change = null)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var game = await db.Games.SingleAsync(Ct);
        change?.Invoke(game);
        await db.SaveChangesAsync(Ct);
        return game;
    }

    // What the migration does.
    private static Task MarkAsync(TestServer server) => ChangeAsync(server, g => g.AwaitsGridPictures = true);

    private static string FileOf(TestServer server, string name) => Path.Join(server.Games, "Alpha", name + ".jpg");

    // Cover, banner and logo in the folder, by what they show. "-" for a missing one.
    private static string[] InFolder(TestServer server) =>
        [.. new[] { "cover", "banner", "logo" }.Select(name => File.Exists(FileOf(server, name))
            ? Encoding.UTF8.GetString(File.ReadAllBytes(FileOf(server, name))[FakeWeb.Picture.Length..])
            : "-")];

    private static async Task<GamePage> PageAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!;

    private static int GridRequests(FakeWeb web)
    {
        lock (web.Log)
            return web.Log.Count(r => r.Address.Host.EndsWith("steamgriddb.com", StringComparison.Ordinal));
    }

    private static readonly string[] Old = [":cover", ":banner", ":logo"];
    private static readonly string[] New = [":grid-grids", ":grid-heroes", ":grid-logos"];

    [Fact]
    public async Task Cover_banner_and_logo_are_exchanged_once()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        var before = await PageAsync(admin, id);
        AddGrid(web);
        await MarkAsync(server);

        await RunAsync(server);

        Assert.Equal(New, InFolder(server));
        var page = await PageAsync(admin, id);
        Assert.NotEqual(before.Cover, page.Cover);
        // The banner leads the pictures of the page.
        Assert.NotEqual(before.Pictures[0], page.Pictures[0]);
        Assert.NotEqual(before.Logo, page.Logo);
        Assert.Equal(
            FakeWeb.Picture.Concat(Encoding.UTF8.GetBytes(":grid-grids")), await admin.GetByteArrayAsync(page.Cover!, Ct));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);

        var requests = GridRequests(web);
        await RunAsync(server);
        Assert.Equal(requests, GridRequests(web));
    }

    [Fact]
    public async Task What_SteamGridDB_has_not_got_stays()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web, "heroes");
        await MarkAsync(server);

        await RunAsync(server);

        Assert.Equal([":cover", ":grid-heroes", ":logo"], InFolder(server));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
    }

    [Fact]
    public async Task A_too_large_picture_is_passed_over_for_the_next_one()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web, "grids", "logos");
        AddList(web, "heroes", (10, TooLarge), (11, "bild:second"));
        await MarkAsync(server);

        await RunAsync(server);

        Assert.Equal([":grid-grids", ":second", ":grid-logos"], InFolder(server));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
        var grid = server.Services.GetRequiredService<SteamGridDb>();
        var banner = await grid.FindBannerAsync(new Entry("Alpha", "steam:1", null), Ct);
        Assert.Equal("steamgriddb:11", banner?.Source);
        Assert.Empty(Paused(server));
    }

    [Fact]
    public async Task Only_too_large_pictures_count_as_none()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web, "grids", "logos");
        AddList(web, "heroes", (10, TooLarge));
        await MarkAsync(server);

        await RunAsync(server);

        Assert.Equal([":grid-grids", ":banner", ":grid-logos"], InFolder(server));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
        Assert.Empty(Paused(server));

        var requests = GridRequests(web);
        await RunAsync(server);
        Assert.Equal(requests, GridRequests(web));
    }

    [Fact]
    public async Task A_new_game_gets_the_banner_from_Steam_if_the_one_of_SteamGridDB_is_too_large()
    {
        var web = Web();
        AddGrid(web, "logos");
        AddList(web, "heroes", (10, TooLarge));
        await using var server = new TestServer(web: web);
        Directory.CreateDirectory(Path.Join(server.Games, "Alpha"));
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        var id = Assert.Single((await TestServer.WaitForBackgroundAsync(admin)).Games).Id;
        (await admin.PostAsync($"/api/games/{id}/details", null, Ct)).EnsureSuccessStatusCode();

        await RunAsync(server);

        Assert.Equal([":cover", ":banner", ":grid-logos"], InFolder(server));
        Assert.Empty(Paused(server));
    }

    [Fact]
    public async Task A_large_banner_and_logo_are_made_smaller()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web, "grids");
        AddList(web, "heroes", (10, "bild:first"), (11, "bild:second"));
        AddList(web, "logos", (10, "bild:first"));
        web.Files["cdn2.steamgriddb.com/heroes-10.jpg"] = () => new ByteArrayContent(LargeBanner.Value);
        web.Files["cdn2.steamgriddb.com/logos-10.jpg"] = () => new ByteArrayContent(LargeLogo.Value);
        await MarkAsync(server);

        await RunAsync(server);

        foreach (var (name, alpha) in new[] { ("banner", false), ("logo", true) })
        {
            var file = Path.Join(server.Games, "Alpha", name + ".webp");
            Assert.InRange(new FileInfo(file).Length, 1, PictureStore.MaxBytes);
            using var picture = Image.NewFromBuffer(await File.ReadAllBytesAsync(file, Ct));
            Assert.Equal((3840, 960), (picture.Width, picture.Height));
            Assert.Equal(alpha, picture.HasAlpha());
            if (alpha)
                Assert.Equal(100, picture[0, 0][^1]);
        }
        Assert.Equal([":grid-grids", "-", "-"], InFolder(server));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
        Assert.Empty(Paused(server));
    }

    [Fact]
    public async Task A_picture_too_large_to_load_is_passed_over_for_the_next_one()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web, "grids", "logos");
        AddList(web, "heroes", (10, "bild:first"), (11, "bild:second"));
        // Only the length is declared, so that nothing that large has to be made.
        web.Files["cdn2.steamgriddb.com/heroes-10.jpg"] = () =>
        {
            var content = new ByteArrayContent(FakeWeb.Picture);
            content.Headers.ContentLength = 50_000_001;
            return content;
        };
        await MarkAsync(server);

        await RunAsync(server);

        Assert.Equal([":grid-grids", ":second", ":grid-logos"], InFolder(server));
        Assert.Empty(Paused(server));
    }

    [Fact]
    public async Task At_most_five_pictures_of_a_kind_are_tried()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        string[] lists = ["grids", "heroes", "logos"];
        foreach (var list in lists)
            AddList(web, list, [.. Enumerable.Range(1, 5).Select(i => (i, TooLarge)), (6, "bild:sixth")]);
        await MarkAsync(server);

        await RunAsync(server);

        Assert.Equal(Old, InFolder(server));
        lock (web.Log)
        {
            foreach (var list in lists)
                Assert.Equal(5, web.Log.Count(r => r.Address.AbsolutePath.StartsWith($"/{list}-", StringComparison.Ordinal)));
        }
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
        Assert.Empty(Paused(server));
    }

    [Fact]
    public async Task Own_chosen_and_deleted_pictures_stay_as_they_are()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await LoadedAsync(server);
        byte[] mine = [.. FakeWeb.Picture, .. ":mine"u8];
        File.Delete(FileOf(server, "cover"));
        await File.WriteAllBytesAsync(FileOf(server, "banner"), mine, Ct);
        AddGrid(web);
        await ChangeAsync(server, g => (g.AwaitsGridPictures, g.Picks) = (true, [new(PictureStore.Logo, "x")]));
        var requests = GridRequests(web);

        await RunAsync(server);

        Assert.Equal(["-", ":mine", ":logo"], InFolder(server));
        Assert.Null((await PageAsync(admin, id)).Cover);
        Assert.Equal(requests, GridRequests(web));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
    }

    [Fact]
    public async Task A_game_without_an_entry_is_left_alone()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web);
        await ChangeAsync(server, g => (g.AwaitsGridPictures, g.MatchState, g.ArtCheckedAt) = (true, "none", null));

        await RunAsync(server);

        Assert.Equal(Old, InFolder(server));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
    }

    [Fact]
    public async Task While_SteamGridDB_does_not_answer_the_old_pictures_stay_and_it_is_tried_again()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        await LoadedAsync(server);
        AddGrid(web);
        await MarkAsync(server);
        web.Failures[Grid] = HttpStatusCode.ServiceUnavailable;

        await RunAsync(server);

        Assert.Equal(Old, InFolder(server));
        Assert.True((await ChangeAsync(server)).AwaitsGridPictures);

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        // The first call may only end the round in which the game was tried.
        await RunAsync(server);
        await RunAsync(server);
        Assert.Equal(New, InFolder(server));
        Assert.False((await ChangeAsync(server)).AwaitsGridPictures);
    }

    [Fact]
    public async Task Without_a_key_nothing_happens_and_the_game_keeps_waiting()
    {
        var web = Web();
        await using var server = new TestServer(web: web, gridKey: "");
        await LoadedAsync(server);
        AddGrid(web);
        await MarkAsync(server);

        Assert.False(await Fetcher(server).FetchNextAsync(Ct));

        Assert.Equal(Old, InFolder(server));
        Assert.Equal(0, GridRequests(web));
        Assert.True((await ChangeAsync(server)).AwaitsGridPictures);
    }

    [Fact]
    public async Task A_lasting_failure_of_SteamGridDB_does_not_hold_up_other_games()
    {
        var web = Web();
        web.Failures[Grid] = HttpStatusCode.Forbidden;
        await using var server = new TestServer(web: web);
        foreach (var title in new[] { "Beta", "Delta", "Epsilon", "Gamma", "Zeta" })
            Directory.CreateDirectory(Path.Join(server.Games, title));
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);

        // The first failures are waited for.
        for (var i = 0; i < 3; i++)
        {
            server.Clock.Advance(SourcePauses.Length);
            Assert.True(await Fetcher(server).FetchNextAsync(Ct));
            if (i < 2)
                Assert.False(await Fetcher(server).FetchNextAsync(Ct));
        }
        // From then on the other games go on during the pause.
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));
        Assert.True(await Fetcher(server).FetchNextAsync(Ct));

        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        Assert.Equal(5, await db.Games.CountAsync(g => g.DetailsCheckedAt != null, Ct));
    }

    [Fact]
    public async Task The_update_marks_games_with_pictures_from_elsewhere()
    {
        var folder = Directory.CreateTempSubdirectory("archieve-migration-").FullName;
        var options = new DbContextOptionsBuilder<ArchieveDb>()
            .UseSqlite($"Data Source={Path.Join(folder, "archieve.db")};Pooling=False").Options;
        await using (var db = new ArchieveDb(options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20270102023950_Passkeys", Ct);
            (string Title, string? Cover, string? Banner, string? Logo)[] games =
            [
                ("Cover", "steam:1", null, null),
                ("Banner", "steamgriddb:1", "folder:x", "steamgriddb:2"),
                ("Logo", null, null, "gog:1"),
                ("Grid", "steamgriddb:1", "steamgriddb-2-abc", null),
                ("None", null, null, null),
            ];
            foreach (var (title, cover, banner, logo) in games)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO Games (Id, Title, Folder, Size, IsGog, AddedAt, IsMissing, PictureCount, CoverSource,
                        BannerSource, LogoSource, Picks, ReloadRequested, PicturesReloadRequested, ReplacePictures,
                        WritingRequested, StartEntries, MoreTexts, PictureEntries, SmallPictures, HiddenVersions,
                        RenamedVersions, Offered, HasHidden)
                    VALUES ({Guid.CreateVersion7()}, {title}, {title}, 0, 0, '2026-01-01 00:00:00', 0, 0, {cover},
                        {banner}, {logo}, '[]', 0, 0, 0, 0, '[]', '[]', '[]', 0, '[]', '[]', '[]', 0)
                    """, Ct);

            await db.Database.MigrateAsync(Ct);
            var marked = await db.Games.Where(g => g.AwaitsGridPictures).OrderBy(g => g.Title).Select(g => g.Title).ToListAsync(Ct);
            Assert.Equal(["Banner", "Cover", "Logo"], marked);
        }
        Directory.Delete(folder, recursive: true);
    }
}
