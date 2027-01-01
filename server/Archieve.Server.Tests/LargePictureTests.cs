using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

/// <summary>Gameplay pictures in full size, and how the small ones of early versions are replaced.</summary>
public class LargePictureTests
{
    private const string Host = "shared.akamai.steamstatic.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] PictureOf(string name) => [.. FakeWeb.Picture, .. Encoding.UTF8.GetBytes(":" + name)];

    // Steam has "Alpha" with three pictures. The small ones differ from the large ones.
    private static FakeWeb Web()
    {
        var web = new FakeWeb
        {
            ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":1,"name":"Alpha"}]}""",
            ["store.steampowered.com/api/appdetails"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["1"] = new
                {
                    data = new
                    {
                        name = "Alpha",
                        screenshots = Enumerable.Range(1, 3).Select(n => new
                        {
                            path_thumbnail = $"https://{Host}/small{n}.jpg", path_full = $"https://{Host}/large{n}.jpg",
                        }),
                    },
                },
            }),
        };
        for (var n = 1; n <= 3; n++)
        {
            web[$"{Host}/small{n}.jpg"] = $"bild:small{n}";
            web[$"{Host}/large{n}.jpg"] = $"bild:large{n}";
        }
        return web;
    }

    /// <summary>A game as an early version left it: the first picture large, the others small.</summary>
    /// <param name="obstacle">Keeps the pictures out of the folder, so that they lie in the data folder alone.</param>
    private static async Task<(HttpClient Admin, Guid Id)> OldAsync(TestServer server, FakeWeb web, bool obstacle = false)
    {
        var folder = Directory.CreateDirectory(Path.Combine(server.Games, "Alpha")).FullName;
        // Rights would not stop the tests if they run as root. A file of the same name stops everyone.
        if (obstacle)
            await File.WriteAllTextAsync(Path.Combine(folder, "Screenshots"), "x", Ct);
        for (var n = 2; n <= 3; n++)
            web[$"{Host}/large{n}.jpg"] = $"bild:small{n}";
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        var id = Assert.Single((await TestServer.WaitForBackgroundAsync(admin)).Games).Id;
        await LoadAsync(admin, id);
        for (var n = 2; n <= 3; n++)
            web[$"{Host}/large{n}.jpg"] = $"bild:large{n}";
        // What the migration does.
        await ChangeAsync(server, g => (g.SmallPictures, g.ArtCheckedAt) = (true, null));
        return (admin, id);
    }

    private static async Task<GamePage> LoadAsync(HttpClient admin, Guid id)
    {
        var response = await admin.PostAsync($"/api/games/{id}/details", null, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
    }

    private static async Task<GamePage> PageAsync(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!;

    private static async Task<Game> ChangeAsync(TestServer server, Action<Game>? change = null)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var game = await db.Games.SingleAsync(Ct);
        change?.Invoke(game);
        await db.SaveChangesAsync(Ct);
        return game;
    }

    private static string Shot(TestServer server, int number) =>
        Path.Combine(server.Games, "Alpha", "Screenshots", $"{number:00}.jpg");

    private static string[] InFolder(TestServer server) =>
        [.. Directory.GetFiles(Path.Combine(server.Games, "Alpha", "Screenshots"))
            .Select(f => Encoding.UTF8.GetString(File.ReadAllBytes(f)[FakeWeb.Picture.Length..])).Order()];

    // The pictures without the banner, as the page shows them.
    private static async Task<List<string>> ShownAsync(HttpClient admin, GamePage page)
    {
        var shown = new List<string>();
        foreach (var address in page.Pictures.Where(p => p.Contains("/pictures/")))
            shown.Add(Encoding.UTF8.GetString((await admin.GetByteArrayAsync(address, Ct))[FakeWeb.Picture.Length..]));
        return shown;
    }

    private static readonly string[] Small = [":large1", ":small2", ":small3"];
    private static readonly string[] Large = [":large1", ":large2", ":large3"];

    [Fact]
    public async Task All_pictures_of_steam_are_the_large_ones()
    {
        await using var server = new TestServer(web: Web());
        Directory.CreateDirectory(Path.Combine(server.Games, "Alpha"));
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        var id = Assert.Single((await TestServer.WaitForBackgroundAsync(admin)).Games).Id;

        Assert.Equal(Large, await ShownAsync(admin, await LoadAsync(admin, id)));
        Assert.Equal(Large, InFolder(server));
    }

    [Fact]
    public async Task All_pictures_of_gog_are_the_large_ones()
    {
        var shots = Enumerable.Range(1, 2).Select(n => new
        {
            formatted_images = new[]
            {
                new { formatter_name = "ggvgm_2x", image_url = $"//images.gog-statics.com/small{n}.jpg" },
                new { formatter_name = "ggvgl_2x", image_url = $"//images.gog-statics.com/large{n}.jpg" },
            },
        });
        var web = new FakeWeb
        {
            ["catalog.gog.com/v1/catalog"] = """{"products":[{"id":"7","title":"Alpha"}]}""",
            ["api.gog.com/products/7"] = JsonSerializer.Serialize(new { title = "Alpha", screenshots = shots }),
        };
        for (var n = 1; n <= 2; n++)
        {
            web[$"images.gog-statics.com/small{n}.jpg"] = $"bild:small{n}";
            web[$"images.gog-statics.com/large{n}.jpg"] = $"bild:large{n}";
        }
        await using var server = new TestServer(web: web);
        Directory.CreateDirectory(Path.Combine(server.Games, "Alpha"));
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        var id = Assert.Single((await TestServer.WaitForBackgroundAsync(admin)).Games).Id;

        Assert.Equal([":large1", ":large2"], await ShownAsync(admin, await LoadAsync(admin, id)));
    }

    [Fact]
    public async Task Small_pictures_are_replaced_in_the_folder_and_get_new_addresses()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        var before = await PageAsync(admin, id);
        Assert.Equal(Small, await ShownAsync(admin, before));

        var page = await LoadAsync(admin, id);
        Assert.Equal(Large, await ShownAsync(admin, page));
        Assert.Equal(Large, InFolder(server));
        Assert.Empty(page.Pictures.Intersect(before.Pictures));
        var game = await ChangeAsync(server);
        Assert.False(game.SmallPictures);
        Assert.NotNull(game.ArtCheckedAt);
    }

    [Fact]
    public async Task Files_without_a_record_are_replaced_if_they_are_exactly_the_old_ones()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        await ChangeAsync(server, g => g.WrittenPictures = null);

        Assert.Equal(Large, await ShownAsync(admin, await LoadAsync(admin, id)));
        Assert.Equal(Large, InFolder(server));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_own_or_changed_file_keeps_all_as_they_are(bool recorded)
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        if (!recorded)
            await ChangeAsync(server, g => g.WrittenPictures = null);
        await File.WriteAllBytesAsync(Shot(server, 2), PictureOf("mine"), Ct);

        await LoadAsync(admin, id);
        Assert.Equal([":large1", ":mine", ":small3"], InFolder(server));
        Assert.Equal([":large1", ":mine", ":small3"], await ShownAsync(admin, await PageAsync(admin, id)));
        Assert.False((await ChangeAsync(server)).SmallPictures);
    }

    [Fact]
    public async Task Chosen_pictures_stay()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        await ChangeAsync(server, g => g.Picks = [new(GameMedia.ScreenshotKind, "x")]);

        await LoadAsync(admin, id);
        Assert.Equal(Small, InFolder(server));
    }

    [Fact]
    public async Task A_deleted_picture_stays_deleted()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        File.Delete(Shot(server, 2));

        var page = await LoadAsync(admin, id);
        Assert.Equal([":large1", ":large3"], InFolder(server));
        Assert.Equal([":large1", ":large3"], await ShownAsync(admin, page));
    }

    [Fact]
    public async Task A_missing_large_picture_keeps_the_small_ones()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        web[$"{Host}/large2.jpg"] = "{}";

        await LoadAsync(admin, id);
        Assert.Equal(Small, InFolder(server));
        Assert.Equal(Small, await ShownAsync(admin, await PageAsync(admin, id)));
        Assert.False((await ChangeAsync(server)).SmallPictures);
    }

    [Fact]
    public async Task A_shop_that_does_not_answer_is_asked_again_later()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web);
        web.Failures[Host] = HttpStatusCode.ServiceUnavailable;

        await LoadAsync(admin, id);
        Assert.Equal(Small, InFolder(server));
        Assert.True((await ChangeAsync(server)).SmallPictures);

        web.Failures.Clear();
        server.Clock.Advance(SourcePauses.Length);
        await LoadAsync(admin, id);
        Assert.Equal(Large, InFolder(server));
    }

    [Fact]
    public async Task Pictures_in_the_data_folder_alone_get_new_addresses_too()
    {
        var web = Web();
        await using var server = new TestServer(web: web);
        var (admin, id) = await OldAsync(server, web, obstacle: true);
        var before = await PageAsync(admin, id);
        Assert.Equal(Small, await ShownAsync(admin, before));

        var page = await LoadAsync(admin, id);
        Assert.Equal(Large, await ShownAsync(admin, page));
        Assert.Empty(page.Pictures.Intersect(before.Pictures));
    }

    [Fact]
    public async Task The_update_marks_games_with_small_pictures_but_not_chosen_ones()
    {
        var folder = Directory.CreateTempSubdirectory("archieve-migration-").FullName;
        var options = new DbContextOptionsBuilder<ArchieveDb>()
            .UseSqlite($"Data Source={Path.Combine(folder, "archieve.db")};Pooling=False").Options;
        await using (var db = new ArchieveDb(options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20270101181724_Bilderauswahl", Ct);
            (string Title, int Count, string? Source, string Picks)[] games =
            [
                ("Small", 3, "steam:1", "[]"),
                ("Banner chosen", 2, "folder:x", """[{"Kind":"banner","Id":"b"}]"""),
                ("Chosen", 2, "a b", """[{"Kind":"screenshots","Id":"a"}]"""),
                ("One", 1, "steam:1", "[]"),
                ("None", 0, null, "[]"),
            ];
            foreach (var (title, count, source, picks) in games)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO Games (Id, Title, Folder, Size, IsGog, AddedAt, IsMissing, PictureCount, PicturesSource,
                        ArtCheckedAt, Picks, ReloadRequested, PicturesReloadRequested, ReplacePictures, WritingRequested,
                        StartEntries, MoreTexts, PictureEntries)
                    VALUES ({Guid.CreateVersion7()}, {title}, {title}, 0, 0, '2026-01-01 00:00:00', 0, {count}, {source},
                        '2026-01-01 00:00:00', {picks}, 0, 0, 0, 0, '[]', '[]', '[]')
                    """, Ct);

            await db.Database.MigrateAsync(Ct);
            var after = await db.Games.OrderBy(g => g.Title).ToListAsync(Ct);
            Assert.Equal(["Banner chosen", "Small"], after.Where(g => g.SmallPictures).Select(g => g.Title));
            Assert.All(after, g => Assert.Equal(g.SmallPictures, g.ArtCheckedAt is null));
        }
        Directory.Delete(folder, recursive: true);
    }
}
