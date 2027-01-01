using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Archieve.Server.Tests;

public class GamePageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeWeb Web() => new()
    {
        ["store.steampowered.com/api/storesearch/"] = """{"items":[{"id":400,"name":"Portal"}]}""",
        ["store.steampowered.com/api/appdetails"] = """
            {"400":{"success":true,"data":{
              "short_description":"R&auml;tsel mit <b>Portalen</b>.",
              "genres":[{"id":"1","description":"Action"}],"developers":["Valve"],
              "release_date":{"coming_soon":false,"date":"10. Okt. 2007"},
              "screenshots":[
                {"id":0,"path_thumbnail":"https://shared.akamai.steamstatic.com/0k.jpg","path_full":"https://shared.akamai.steamstatic.com/0.jpg?t=1"},
                {"id":1,"path_thumbnail":"https://shared.akamai.steamstatic.com/1k.jpg","path_full":"https://shared.akamai.steamstatic.com/1.jpg"},
                {"id":2,"path_thumbnail":"https://example.com/2k.jpg","path_full":"https://example.com/2.jpg"}]}}}
            """,
        ["shared.akamai.steamstatic.com/0.jpg"] = "bild",
        ["shared.akamai.steamstatic.com/1k.jpg"] = "bild",

        ["catalog.gog.com/v1/catalog"] = """
            {"products":[{"id":"9","title":"Gothic","genres":[{"name":"Rollenspiel","slug":"rpg"}],
              "developers":["Piranha Bytes"],"releaseDate":"2001.03.15"}]}
            """,
        ["api.gog.com/products/9"] = """
            {"id":9,"description":{"lead":"","full":"<p>Die Barriere.</p>","whats_cool_about_it":""},
             "screenshots":[{"image_id":"a","formatted_images":[
               {"formatter_name":"ggvgl_2x","image_url":"//images-1.gog-statics.com/a.jpg"}]}]}
            """,
        ["images-1.gog-statics.com/a.jpg"] = "bild",
    };

    private static async Task<(HttpClient Admin, Guid Id)> AddGameAsync(TestServer server, string title)
    {
        var admin = await AddGamesAsync(server, title);
        return (admin, Assert.Single((await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct))!.Games).Id);
    }

    private static async Task<HttpClient> AddGamesAsync(TestServer server, params string[] titles)
    {
        var admin = await server.CreateAdminAsync();
        foreach (var title in titles)
            Directory.CreateDirectory(Path.Combine(server.Games, title));
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        return admin;
    }

    private static async Task<GamePage> LoadDetailsAsync(HttpClient client, Guid id)
    {
        var response = await client.PostAsync($"/api/games/{id}/details", null, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
    }

    [Fact]
    public async Task Details_are_looked_up_once_and_then_stored()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await AddGameAsync(server, "Portal");
        Assert.True((await admin.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!.DetailsPending);

        var page = await LoadDetailsAsync(admin, id);
        Assert.False(page.DetailsPending);
        Assert.Equal(("Rätsel mit Portalen.", "Action", "Valve", 2007), (page.Description, page.Genre, page.Developer, page.Year));
        // The third picture is not on Steam's own site.
        Assert.Equal(2, page.Pictures.Count);
        Assert.Equal(FakeWeb.Picture, await admin.GetByteArrayAsync(page.Pictures[1], Ct));

        var library = await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct);
        Assert.Equal(page.Pictures[0], Assert.Single(library!.Games).Picture);
        Assert.Equivalent(page, await admin.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct));
    }

    [Fact]
    public async Task Gog_steps_in_for_games_that_Steam_does_not_have()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await AddGameAsync(server, "Gothic");

        var page = await LoadDetailsAsync(admin, id);
        Assert.Equal(("Die Barriere.", "Rollenspiel", "Piranha Bytes", 2001), (page.Description, page.Genre, page.Developer, page.Year));
        Assert.Single(page.Pictures);
    }

    [Fact]
    public async Task After_a_failure_the_source_gets_a_pause_and_then_another_try()
    {
        var web = Web();
        web.Failures["store.steampowered.com"] = HttpStatusCode.TooManyRequests;
        await using var server = new TestServer(web: web);
        var (admin, id) = await AddGameAsync(server, "Portal");

        Assert.True((await LoadDetailsAsync(admin, id)).DetailsPending);
        web.Failures.Clear();
        Assert.True((await LoadDetailsAsync(admin, id)).DetailsPending);

        server.Clock.Advance(SourcePauses.Length);
        Assert.Equal("Valve", (await LoadDetailsAsync(admin, id)).Developer);
    }

    [Fact]
    public async Task The_library_learns_all_genres_without_anyone_opening_a_page()
    {
        await using var server = new TestServer(web: Web());
        var admin = await AddGamesAsync(server, "Gothic", "Niemand kennt das", "Portal");

        var fetcher = server.Services.GetRequiredService<DetailsFetcher>();
        for (var i = 0; i < 3; i++)
            Assert.True(await fetcher.FetchNextAsync(Ct));
        Assert.False(await fetcher.FetchNextAsync(Ct));

        var library = await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct);
        Assert.Equal(
            [("Gothic", "Rollenspiel"), ("Niemand kennt das", null), ("Portal", "Action")],
            library!.Games.OrderBy(g => g.Title).Select(g => (g.Title, g.Genre)));
    }

    [Fact]
    public async Task In_the_background_a_failing_source_is_waited_for_and_no_game_holds_up_the_others()
    {
        var web = Web();
        web.Failures["api.gog.com"] = HttpStatusCode.ServiceUnavailable;
        await using var server = new TestServer(web: web);
        var admin = await AddGamesAsync(server, "Gothic", "Portal");
        var fetcher = server.Services.GetRequiredService<DetailsFetcher>();

        Assert.True(await fetcher.FetchNextAsync(Ct));
        Assert.False(await fetcher.FetchNextAsync(Ct));
        server.Clock.Advance(SourcePauses.Length);
        Assert.True(await fetcher.FetchNextAsync(Ct));
        var library = await admin.GetFromJsonAsync<LibraryInfo>("/api/library", Ct);
        Assert.Equal([null, "Action"], library!.Games.OrderBy(g => g.Title).Select(g => g.Genre));
    }

    [Fact]
    public async Task Unknown_games_and_strangers_get_nothing()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await AddGameAsync(server, "Portal");

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{Guid.NewGuid()}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/games/{id}/pictures/0", Ct)).StatusCode);
        var stranger = server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync($"/api/games/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.PostAsync($"/api/games/{id}/details", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync($"/api/games/{id}/pictures/0", Ct)).StatusCode);
    }

    [Fact]
    public void Long_texts_end_with_a_whole_sentence()
    {
        var text = StoreText.ToMarkdown(string.Concat(Enumerable.Repeat("<p>Ein Satz mit einigen Wörtern.</p>", 50)))!;
        Assert.InRange(text.Length, 500, 700);
        Assert.EndsWith("Wörtern.", text);
        Assert.Null(StoreText.ToMarkdown("<br>&nbsp;"));
    }

    [Theory]
    [InlineData("<h2>Neu</h2><p>Mit <b>Ton</b>.</p><ul><li>Eins</li><li><p>Zwei</p></li></ul>Ende", "### Neu\n\nMit Ton.\n\n- Eins\n- Zwei\n\nEnde")]
    [InlineData("F*CK &lt;b&gt; [x] a_b R&amp;D", @"F\*CK \<b> \[x\] a\_b R&D")]
    [InlineData("1998. Der Anfang<br># 1 der Charts<br>- und mehr", "1998\\. Der Anfang\n\n\\# 1 der Charts\n\n\\- und mehr")]
    public void Texts_of_the_stores_become_markdown(string html, string expected) =>
        Assert.Equal(expected, StoreText.ToMarkdown(html));

    [Fact]
    public async Task Admins_write_their_own_description_and_get_the_found_one_back()
    {
        await using var server = new TestServer(web: Web());
        var (admin, id) = await AddGameAsync(server, "Portal");
        var url = $"/api/games/{id}/description";
        async Task<GamePage> ChangeAsync(string? text)
        {
            var response = await admin.PutAsJsonAsync(url, new DescriptionChange(text), Ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!;
        }

        Assert.Equal("# Hallo\n\n**Welt**", (await ChangeAsync(" # Hallo\r\n\r\n**Welt** ")).Description);
        // Looking up the details later must not replace it.
        var page = await LoadDetailsAsync(admin, id);
        Assert.Equal(("# Hallo\n\n**Welt**", true, "Valve"), (page.Description, page.HasOwnDescription, page.Developer));

        page = await ChangeAsync("  ");
        Assert.Equal(("Rätsel mit Portalen.", false), (page.Description, page.HasOwnDescription));
        Assert.False((await ChangeAsync(page.Description)).HasOwnDescription);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(url, new DescriptionChange(new string('x', 20_001)), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"/api/games/{Guid.NewGuid()}/description", new DescriptionChange("x"), Ct)).StatusCode);
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync(url, new DescriptionChange("x"), Ct)).StatusCode);
    }

    private static Task<HttpResponseMessage> PutStartFileAsync(HttpClient client, Guid id, string system, string? path) =>
        client.PutAsJsonAsync($"/api/games/{id}/start-files/{system}", new StartEntriesChange(path is null ? [] : [new(path)]), Ct);

    private static async Task<StartFiles> StartFilesAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<GamePage>($"/api/games/{id}", Ct))!.StartFiles;

    [Fact]
    public async Task Start_files_are_set_and_removed_for_each_system()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, "Portal");
        Assert.Equal(new StartFiles(null, null, null), await StartFilesAsync(admin, id));

        var response = await PutStartFileAsync(admin, id, "windows", @"  Bin\Game.exe ");
        Assert.Equal(new StartFiles("Bin/Game.exe", null, null), (await response.Content.ReadFromJsonAsync<GamePage>(Ct))!.StartFiles);
        await PutStartFileAsync(admin, id, "linux", "game.sh");
        await PutStartFileAsync(admin, id, "mac", "Game.app/Contents/MacOS/Game");
        await PutStartFileAsync(admin, id, "linux", "start.sh");
        Assert.Equal(new StartFiles("Bin/Game.exe", "start.sh", "Game.app/Contents/MacOS/Game"), await StartFilesAsync(admin, id));

        foreach (var system in new[] { "windows", "linux", "mac" })
            (await PutStartFileAsync(admin, id, system, null)).EnsureSuccessStatusCode();
        Assert.Equal(new StartFiles(null, null, null), await StartFilesAsync(admin, id));
    }

    [Theory]
    [InlineData("/a.exe")]
    [InlineData(@"C:\a.exe")]
    [InlineData(@"\\server\a.exe")]
    [InlineData("../a.exe")]
    [InlineData("a/../../b.exe")]
    [InlineData("a//b.exe")]
    [InlineData("./a.exe")]
    [InlineData("a/")]
    [InlineData("a/.. /b.exe")]
    [InlineData("a/ b.exe")]
    [InlineData("a.exe:x")]
    [InlineData("a\u0001.exe")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Paths_that_could_leave_the_game_are_rejected(string? path)
    {
        // Null stands for a path that is too long.
        path ??= new string('a', 1001);
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, "Portal");
        await PutStartFileAsync(admin, id, "windows", "Game.exe");

        Assert.Equal(HttpStatusCode.BadRequest, (await PutStartFileAsync(admin, id, "windows", path)).StatusCode);
        // Also next to a good one, nothing is saved.
        var both = new StartEntriesChange([new("Other.exe"), new(path)]);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/games/{id}/start-files/windows", both, Ct)).StatusCode);
        Assert.Equal(new StartFiles("Game.exe", null, null), await StartFilesAsync(admin, id));
    }

    [Fact]
    public async Task Only_admins_set_start_files_of_games_and_systems_that_exist()
    {
        await using var server = new TestServer();
        var (admin, id) = await AddGameAsync(server, "Portal");
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");

        foreach (var system in new[] { "amiga", "Windows" })
            Assert.Equal(HttpStatusCode.NotFound, (await PutStartFileAsync(admin, id, system, "a.exe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PutStartFileAsync(admin, Guid.NewGuid(), "windows", "a.exe")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutStartFileAsync(member, id, "windows", "a.exe")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutStartFileAsync(server.CreateClient(), id, "windows", "a.exe")).StatusCode);
        Assert.Equal(new StartFiles(null, null, null), await StartFilesAsync(member, id));
    }
}
