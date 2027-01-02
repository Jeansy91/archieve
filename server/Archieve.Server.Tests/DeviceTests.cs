using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Archieve.Server.Tests;

public class DeviceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly List<DeviceFolder> Folders =
        [new(@"C:\Spiele", 5_000_000_000, true), new(@"D:\Spiele", null, false)];

    private sealed record Library(HttpClient Admin, Guid Portal, Guid Tux);

    /// <summary>"Portal" has a version for Windows, "Tux" one for Linux only.</summary>
    private static async Task<Library> LibraryAsync(TestServer server)
    {
        foreach (var path in new[] { "Portal/portal.exe", "Tux/v1.0-linux.zip" }.Select(file => Path.Join(server.Games, file)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
        var games = (await TestServer.AllGamesAsync(admin)).Games;
        var library = new Library(admin, games.Single(g => g.Title == "Portal").Id, games.Single(g => g.Title == "Tux").Id);
        foreach (var id in new[] { library.Portal, library.Tux })
            (await admin.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange(null, "none"), Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/manage/releases", new ReleaseRequest(
            [new(library.Portal, "windows", "portal.exe"), new(library.Tux, "linux", "tux.sh")]), Ct)).EnsureSuccessStatusCode();
        return library;
    }

    /// <summary>A further session of a user, sent the way the client sends it.</summary>
    private static async Task<HttpClient> SignInPcAsync(TestServer server, string user)
    {
        var client = server.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var response = await client.PostAsJsonAsync("/api/login", new Credentials(user, TestServer.Password), Ct);
        response.EnsureSuccessStatusCode();
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", cookie[(SessionAuth.CookieName.Length + 1)..]);
        return client;
    }

    private static DeviceRegistration Registration(
        string name = "Büro-PC", string system = "windows", List<DeviceFolder>? folders = null, List<Guid>? games = null) =>
        new(name, system, folders ?? Folders, games ?? []);

    private static async Task<(HttpClient Client, Guid Id)> PcAsync(
        TestServer server, string user = "Jens", DeviceRegistration? registration = null)
    {
        var client = await SignInPcAsync(server, user);
        return (client, await RegisterAsync(client, registration ?? Registration()));
    }

    private static async Task<Guid> RegisterAsync(HttpClient pc, DeviceRegistration registration)
    {
        var response = await pc.PutAsJsonAsync("/api/device", registration, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DeviceId>(Ct))!.Id;
    }

    private static async Task<Install> InstallAsync(HttpClient browser, Guid game, Guid device, string? folder = null)
    {
        var response = await browser.PostAsJsonAsync("/api/installs", new InstallRequest(game, device, folder), Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<Install>(Ct))!;
    }

    private static async Task<DeviceOrders> PollAsync(HttpClient pc, string? seen = null) =>
        (await pc.GetFromJsonAsync<DeviceOrders>(
            "/api/device/orders" + (seen is null ? "" : $"?seen={Uri.EscapeDataString(seen)}"), Ct))!;

    private static Task<HttpResponseMessage> ReportAsync(
        HttpClient pc, Guid order, string state, long done = 0, long total = 0, string? error = null) =>
        pc.PutAsJsonAsync($"/api/device/orders/{order}", new OrderReport(state, done, total, error), Ct);

    private static async Task<Install[]> InstallsAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<Install[]>("/api/installs", Ct))!;

    private static async Task<DeviceInfo[]> DevicesAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<DeviceInfo[]>("/api/devices", Ct))!;

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string? detail = null)
    {
        Assert.Equal(status, response.StatusCode);
        if (detail is not null)
            Assert.Contains(detail, (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Detail);
    }

    private static T InDatabase<T>(TestServer server, Func<ArchieveDb, T> read)
    {
        using var scope = server.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<ArchieveDb>());
    }

    private static (int Devices, int Orders) Count(TestServer server) =>
        InDatabase(server, db => (db.Devices.Count(), db.InstallOrders.Count()));

    private static DeviceHub Hub(TestServer server) => server.Services.GetRequiredService<DeviceHub>();

    [Fact]
    public async Task A_pc_registers_updates_and_is_listed_by_name()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        await PcAsync(server, registration: Registration("anderer PC", "linux", []));

        Assert.Equal(id, await RegisterAsync(pc, Registration("  Wohnzimmer  ", games: [library.Portal, library.Portal])));

        var devices = await DevicesAsync(library.Admin);
        Assert.Equal(["anderer PC", "Wohnzimmer"], devices.Select(d => d.Name));
        var device = devices[1];
        Assert.Equal((id, "windows", true), (device.Id, device.System, device.IsOnline));
        Assert.Equal(Folders, device.Folders);
        Assert.Equal([library.Portal], device.Games);
        Assert.Equal(server.Clock.GetUtcNow().UtcDateTime, device.LastSeenAt);

        Assert.Equal(HttpStatusCode.NoContent, (await pc.DeleteAsync("/api/device", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await pc.DeleteAsync("/api/device", Ct)).StatusCode);
        Assert.Single(await DevicesAsync(library.Admin));
        await AssertProblemAsync(await pc.GetAsync("/api/device/orders", Ct), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_user_can_only_connect_20_pcs()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        await server.CreateMemberAsync(library.Admin, "Mia");
        var (first, firstId) = await PcAsync(server);
        for (var i = 1; i < 20; i++)
            await PcAsync(server);
        var further = await SignInPcAsync(server, "Jens");

        await AssertProblemAsync(
            await further.PutAsJsonAsync("/api/device", Registration(), Ct),
            HttpStatusCode.Conflict, "Du hast schon 20 PCs verbunden.");
        Assert.Equal(20, Count(server).Devices);
        Assert.Equal(firstId, await RegisterAsync(first, Registration("neuer Name")));
        await PcAsync(server, "Mia");

        Assert.True((await library.Admin.DeleteAsync($"/api/devices/{firstId}", Ct)).IsSuccessStatusCode);
        await RegisterAsync(further, Registration());
    }

    [Fact]
    public async Task Only_games_of_the_library_are_kept_for_a_pc()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);

        await PcAsync(server, registration: Registration(games: [Guid.NewGuid(), library.Tux, Guid.NewGuid()]));

        Assert.Equal([library.Tux], Assert.Single(await DevicesAsync(library.Admin)).Games);
    }

    [Fact]
    public async Task A_new_poll_ends_the_one_before()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        Hub(server).WaitTime = TimeSpan.FromMinutes(5);
        var seen = (await PollAsync(pc)).Revision;
        var first = PollAsync(pc, seen);
        await Task.Delay(300, Ct);
        Assert.False(first.IsCompleted);

        var second = PollAsync(pc, seen);

        Assert.Equal(seen, (await first.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Revision);
        await Task.Delay(300, Ct);
        Assert.False(second.IsCompleted);
        var order = await InstallAsync(library.Admin, library.Portal, id);
        var news = await second.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(order.Id, Assert.Single(news.Orders).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removed_pc_is_forgotten(bool byItself)
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        var order = await InstallAsync(library.Admin, library.Portal, id);
        Assert.True((await ReportAsync(pc, order.Id, "loading", 3, 10)).IsSuccessStatusCode);
        Hub(server).WaitTime = TimeSpan.FromMinutes(5);
        var seen = (await PollAsync(pc)).Revision;
        var waiting = pc.GetAsync($"/api/device/orders?seen={seen}", Ct);
        await Task.Delay(300, Ct);
        Assert.False(waiting.IsCompleted);

        var response = byItself
            ? await pc.DeleteAsync("/api/device", Ct)
            : await library.Admin.DeleteAsync($"/api/devices/{id}", Ct);

        Assert.True(response.IsSuccessStatusCode);
        await AssertProblemAsync(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct), HttpStatusCode.NotFound);
        Assert.Equal(DateTime.MinValue, Hub(server).LastSeen(id, DateTime.MinValue));
        Assert.Equal((0L, 0L), Hub(server).ProgressOf(id, order.Id));
    }

    [Fact]
    public async Task A_new_pc_clears_away_those_that_were_silent_for_a_day()
    {
        await using var server = new TestServer();
        await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        Hub(server).WaitTime = TimeSpan.FromMinutes(5);
        var seen = (await PollAsync(pc)).Revision;

        server.Clock.Advance(TimeSpan.FromHours(23));
        await PcAsync(server);
        Assert.NotEqual(DateTime.MinValue, Hub(server).LastSeen(id, DateTime.MinValue));
        server.Clock.Advance(TimeSpan.FromHours(2));
        await PcAsync(server);
        Assert.Equal(DateTime.MinValue, Hub(server).LastSeen(id, DateTime.MinValue));

        // What it has seen is not taken for current, so it is answered at once.
        var news = await PollAsync(pc, seen).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotEqual(seen, news.Revision);
    }

    [Fact]
    public async Task The_device_endpoints_refuse_the_cookie_of_a_browser()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);

        foreach (var response in new[]
                 {
                     await library.Admin.PutAsJsonAsync("/api/device", Registration(), Ct),
                     await library.Admin.DeleteAsync("/api/device", Ct),
                     await library.Admin.GetAsync("/api/device/orders", Ct),
                     await ReportAsync(library.Admin, Guid.NewGuid(), "done"),
                 })
            await AssertProblemAsync(response, HttpStatusCode.Forbidden, "Client");
        Assert.Equal((0, 0), Count(server));

        var anonymous = server.CreateClient();
        await AssertProblemAsync(await anonymous.GetAsync("/api/devices", Ct), HttpStatusCode.Unauthorized);
        await AssertProblemAsync(await anonymous.GetAsync("/api/installs", Ct), HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nobody_sees_or_touches_the_pcs_of_others(bool ownerIsAdmin)
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (member, _) = await server.CreateMemberAsync(library.Admin, "Mia");
        var (owner, ownerName) = ownerIsAdmin ? (library.Admin, "Jens") : (member, "Mia");
        var (other, otherName) = ownerIsAdmin ? (member, "Mia") : (library.Admin, "Jens");
        var (pc, id) = await PcAsync(server, ownerName);
        var (otherPc, otherId) = await PcAsync(server, otherName);
        var order = await InstallAsync(owner, library.Portal, id);
        Assert.True((await ReportAsync(pc, order.Id, "failed", error: "Kein Platz.")).IsSuccessStatusCode);

        Assert.Equal([otherId], (await DevicesAsync(other)).Select(d => d.Id));
        Assert.Empty(await InstallsAsync(other));
        Assert.Empty((await PollAsync(otherPc)).Orders);
        await AssertProblemAsync(await other.DeleteAsync($"/api/devices/{id}", Ct), HttpStatusCode.NotFound);
        await AssertProblemAsync(
            await other.PostAsJsonAsync("/api/installs", new InstallRequest(library.Portal, id, null), Ct),
            HttpStatusCode.NotFound, "Diesen PC gibt es nicht.");
        await AssertProblemAsync(await other.PostAsync($"/api/installs/{order.Id}/retry", null, Ct), HttpStatusCode.NotFound);
        await AssertProblemAsync(await other.DeleteAsync($"/api/installs/{order.Id}", Ct), HttpStatusCode.NotFound);
        await AssertProblemAsync(await ReportAsync(otherPc, order.Id, "done"), HttpStatusCode.NotFound);
        Assert.True((await otherPc.DeleteAsync("/api/device", Ct)).IsSuccessStatusCode);

        var kept = Assert.Single(await InstallsAsync(owner));
        Assert.Equal((order.Id, "failed"), (kept.Id, kept.State));
        Assert.Equal([id], (await DevicesAsync(owner)).Select(d => d.Id));
    }

    [Fact]
    public async Task A_second_pc_of_the_same_user_cannot_report_an_order()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (_, id) = await PcAsync(server);
        var (second, _) = await PcAsync(server);
        var order = await InstallAsync(library.Admin, library.Portal, id);

        await AssertProblemAsync(await ReportAsync(second, order.Id, "done"), HttpStatusCode.NotFound);
        Assert.Empty((await PollAsync(second)).Orders);
    }

    [Fact]
    public async Task An_order_goes_from_the_browser_to_the_pc_and_is_done()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        var before = await PollAsync(pc);
        Assert.Equal(id, before.Device);
        Assert.Empty(before.Orders);

        var order = await InstallAsync(library.Admin, library.Portal, id, @"D:\Spiele");
        Assert.Equal((id, "Büro-PC", true), (order.Device.Id, order.Device.Name, order.Device.IsOnline));
        Assert.Equal((library.Portal, "Portal", "waiting", @"D:\Spiele"),
            (order.Game.Id, order.Game.Title, order.State, order.Folder));

        var news = await PollAsync(pc, before.Revision);
        Assert.NotEqual(before.Revision, news.Revision);
        Assert.Equal(new DeviceOrder(order.Id, library.Portal, "Portal", @"D:\Spiele"), Assert.Single(news.Orders));

        Assert.Equal(HttpStatusCode.NoContent, (await ReportAsync(pc, order.Id, "loading", 3, 10)).StatusCode);
        var loading = Assert.Single(await InstallsAsync(library.Admin));
        Assert.Equal(("loading", 3L, 10L), (loading.State, loading.Done, loading.Total));
        // Progress does not wake the PC itself.
        Assert.Equal(news.Revision, Hub(server).Revision(id));

        Assert.True((await ReportAsync(pc, order.Id, "done", 10, 10)).IsSuccessStatusCode);
        // A report that comes late changes nothing.
        Assert.Equal(HttpStatusCode.NoContent, (await ReportAsync(pc, order.Id, "loading", 4, 10)).StatusCode);
        var done = Assert.Single(await InstallsAsync(library.Admin));
        Assert.Equal(("done", 10L, 10L), (done.State, done.Done, done.Total));
        Assert.Empty((await PollAsync(pc)).Orders);
        Assert.Equal([library.Portal], Assert.Single(await DevicesAsync(library.Admin)).Games);
        await AssertProblemAsync(
            await library.Admin.PostAsJsonAsync("/api/installs", new InstallRequest(library.Portal, id, null), Ct),
            HttpStatusCode.Conflict, "schon installiert");

        Assert.Equal(HttpStatusCode.NoContent, (await library.Admin.DeleteAsync($"/api/installs/{order.Id}", Ct)).StatusCode);
        Assert.Empty(await InstallsAsync(library.Admin));
        await AssertProblemAsync(await ReportAsync(pc, order.Id, "done"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_failed_order_can_be_retried_or_replaced()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        var order = await InstallAsync(library.Admin, library.Portal, id);
        await AssertProblemAsync(
            await library.Admin.PostAsync($"/api/installs/{order.Id}/retry", null, Ct), HttpStatusCode.Conflict);

        var error = new string('a', 999) + "😀" + "zu lang";
        Assert.True((await ReportAsync(pc, order.Id, "failed", 1, 2, error)).IsSuccessStatusCode);
        var failed = Assert.Single(await InstallsAsync(library.Admin));
        Assert.Equal(("failed", new string('a', 999)), (failed.State, failed.Error));
        var empty = await PollAsync(pc);
        Assert.Empty(empty.Orders);

        var response = await library.Admin.PostAsync($"/api/installs/{order.Id}/retry", null, Ct);
        var retried = (await response.Content.ReadFromJsonAsync<Install>(Ct))!;
        Assert.Equal((order.Id, "waiting", null, 0L, 0L),
            (retried.Id, retried.State, retried.Error, retried.Done, retried.Total));
        var again = await PollAsync(pc, empty.Revision);
        Assert.Equal(order.Id, Assert.Single(again.Orders).Id);

        Assert.True((await ReportAsync(pc, order.Id, "failed")).IsSuccessStatusCode);
        var replaced = await InstallAsync(library.Admin, library.Portal, id);
        Assert.NotEqual(order.Id, replaced.Id);
        Assert.Equal(replaced.Id, Assert.Single(await InstallsAsync(library.Admin)).Id);
    }

    [Fact]
    public async Task Finished_orders_are_removed_after_a_week()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        var order = await InstallAsync(library.Admin, library.Portal, id);
        Assert.True((await ReportAsync(pc, order.Id, "failed", 1, 2)).IsSuccessStatusCode);

        server.Clock.Advance(TimeSpan.FromDays(6));
        Assert.Single(await InstallsAsync(library.Admin));
        server.Clock.Advance(TimeSpan.FromDays(2));
        Assert.Empty(await InstallsAsync(library.Admin));
        Assert.Equal((0L, 0L), Hub(server).ProgressOf(id, order.Id));
    }

    [Fact]
    public async Task Orders_that_cannot_work_are_refused()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (_, id) = await PcAsync(server);
        var (_, bare) = await PcAsync(server, registration: Registration(folders: []));

        Task<HttpResponseMessage> Post(Guid game, Guid device, string? folder = null) =>
            library.Admin.PostAsJsonAsync("/api/installs", new InstallRequest(game, device, folder), Ct);

        await AssertProblemAsync(await Post(library.Portal, Guid.NewGuid()), HttpStatusCode.NotFound, "Diesen PC gibt es nicht.");
        await AssertProblemAsync(await Post(Guid.NewGuid(), id), HttpStatusCode.NotFound, "Spiel");
        await AssertProblemAsync(await Post(library.Portal, id, @"E:\Spiele"), HttpStatusCode.BadRequest, "Ordner");
        await AssertProblemAsync(await Post(library.Portal, bare), HttpStatusCode.Conflict, "Client");
        await AssertProblemAsync(await Post(library.Tux, id), HttpStatusCode.Conflict, "System");

        Directory.Delete(Path.Join(server.Games, "Portal"), recursive: true);
        await AssertProblemAsync(await Post(library.Portal, id), HttpStatusCode.Conflict, "nicht erreichbar");
        (await library.Admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await AssertProblemAsync(await Post(library.Portal, id), HttpStatusCode.NotFound, "Spiel");
        Assert.Equal(0, Count(server).Orders);
    }

    [Fact]
    public async Task Only_released_games_can_be_ordered()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        Task<HttpResponseMessage> Post() =>
            library.Admin.PostAsJsonAsync("/api/installs", new InstallRequest(library.Portal, id, null), Ct);
        async Task ReleaseAsync(bool isReleased) =>
            (await library.Admin.PostAsJsonAsync(
                isReleased ? "/api/manage/releases" : "/api/manage/releases/undo",
                new ReleaseRequest([new(library.Portal, "windows", "portal.exe")]), Ct)).EnsureSuccessStatusCode();

        await ReleaseAsync(false);
        await AssertProblemAsync(await Post(), HttpStatusCode.Conflict, "nicht freigegeben");

        await ReleaseAsync(true);
        var order = await InstallAsync(library.Admin, library.Portal, id);
        (await ReportAsync(pc, order.Id, "failed", error: "Kaputt")).EnsureSuccessStatusCode();
        await ReleaseAsync(false);
        await AssertProblemAsync(
            await library.Admin.PostAsync($"/api/installs/{order.Id}/retry", null, Ct), HttpStatusCode.Conflict, "nicht freigegeben");
    }

    [Fact]
    public async Task The_same_order_is_only_added_once_even_at_the_same_time()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (_, id) = await PcAsync(server);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            library.Admin.PostAsJsonAsync("/api/installs", new InstallRequest(library.Portal, id, null), Ct)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, Count(server).Orders);
    }

    [Fact]
    public async Task A_waiting_pc_is_woken_by_a_new_order_and_by_a_cancel()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        Hub(server).WaitTime = TimeSpan.FromMinutes(5);
        var seen = (await PollAsync(pc)).Revision;

        var waiting = PollAsync(pc, seen);
        await Task.Delay(300, Ct);
        Assert.False(waiting.IsCompleted);
        var order = await InstallAsync(library.Admin, library.Portal, id);
        var added = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(order.Id, Assert.Single(added.Orders).Id);

        waiting = PollAsync(pc, added.Revision);
        await Task.Delay(300, Ct);
        Assert.False(waiting.IsCompleted);
        Assert.True((await library.Admin.DeleteAsync($"/api/installs/{order.Id}", Ct)).IsSuccessStatusCode);
        var cancelled = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Empty(cancelled.Orders);
        Assert.Equal(id, cancelled.Device);
    }

    [Fact]
    public async Task Waiting_ends_after_its_time_and_when_the_server_stops()
    {
        await using var server = new TestServer();
        await LibraryAsync(server);
        var (pc, _) = await PcAsync(server);
        Hub(server).WaitTime = TimeSpan.FromMilliseconds(200);
        var seen = (await PollAsync(pc)).Revision;

        Assert.Equal(seen, (await PollAsync(pc, seen)).Revision);
        // A revision of an earlier run of the server is answered at once.
        Hub(server).WaitTime = TimeSpan.FromMinutes(5);
        Assert.Equal(seen, (await PollAsync(pc, "früher-0").WaitAsync(TimeSpan.FromSeconds(10), Ct)).Revision);
        Assert.NotEqual(seen, new DeviceHub(server.Clock).Revision(Guid.Empty));

        var waiting = PollAsync(pc, seen);
        await Task.Delay(300, Ct);
        Assert.False(waiting.IsCompleted);
        server.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(seen, (await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Revision);
    }

    [Fact]
    public async Task Removing_a_pc_signs_it_out_and_ends_its_waiting()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, id) = await PcAsync(server);
        await InstallAsync(library.Admin, library.Portal, id);
        Hub(server).WaitTime = TimeSpan.FromMinutes(5);
        var waiting = pc.GetAsync($"/api/device/orders?seen={(await PollAsync(pc)).Revision}", Ct);
        await Task.Delay(300, Ct);
        Assert.False(waiting.IsCompleted);

        Assert.Equal(HttpStatusCode.NoContent, (await library.Admin.DeleteAsync($"/api/devices/{id}", Ct)).StatusCode);

        await AssertProblemAsync(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct), HttpStatusCode.NotFound);
        await AssertProblemAsync(await pc.GetAsync("/api/device/orders", Ct), HttpStatusCode.Unauthorized);
        Assert.Equal((0, 0), Count(server));
        Assert.Empty(await DevicesAsync(library.Admin));
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("password")]
    [InlineData("user")]
    [InlineData("cleanup")]
    public async Task A_pc_and_its_orders_go_with_its_session(string how)
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (member, user) = await server.CreateMemberAsync(library.Admin, "Mia");
        var (pc, id) = await PcAsync(server, "Mia");
        await InstallAsync(member, library.Portal, id);
        Assert.Equal((1, 1), Count(server));

        var response = how switch
        {
            "logout" => await pc.PostAsync("/api/logout", null, Ct),
            "password" => await member.PutAsJsonAsync(
                "/api/account/password", new PasswordChange(TestServer.Password, "ein anderes Passwort"), Ct),
            "user" => await library.Admin.DeleteAsync($"/api/users/{user.Id}", Ct),
            // Expired sessions are cleared away at the next sign-in.
            _ => await SignInLaterAsync(),
        };
        response.EnsureSuccessStatusCode();

        Assert.Equal((0, 0), Count(server));

        async Task<HttpResponseMessage> SignInLaterAsync()
        {
            server.Clock.Advance(SessionAuth.Lifetime + TimeSpan.FromDays(1));
            return await server.CreateClient().PostAsJsonAsync(
                "/api/login", new Credentials("Jens", TestServer.Password), Ct);
        }
    }

    [Fact]
    public async Task A_pc_with_an_expired_session_is_neither_listed_nor_usable()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (_, id) = await PcAsync(server);
        var order = await InstallAsync(library.Admin, library.Portal, id);

        server.Clock.Advance(TimeSpan.FromDays(29));
        var browser = await SignInPcAsync(server, "Jens");
        server.Clock.Advance(TimeSpan.FromDays(2));

        Assert.Empty(await DevicesAsync(browser));
        Assert.Empty(await InstallsAsync(browser));
        await AssertProblemAsync(await browser.DeleteAsync($"/api/devices/{id}", Ct), HttpStatusCode.NotFound);
        await AssertProblemAsync(await browser.DeleteAsync($"/api/installs/{order.Id}", Ct), HttpStatusCode.NotFound);
        await AssertProblemAsync(
            await browser.PostAsJsonAsync("/api/installs", new InstallRequest(library.Portal, id, null), Ct),
            HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_pc_is_online_while_it_keeps_asking()
    {
        await using var server = new TestServer();
        var library = await LibraryAsync(server);
        var (pc, _) = await PcAsync(server);
        var registered = server.Clock.GetUtcNow().UtcDateTime;
        DateTime Stored() => InDatabase(server, db => db.Devices.Single().LastSeenAt);
        async Task<DeviceInfo> Device() => Assert.Single(await DevicesAsync(library.Admin));

        server.Clock.Advance(TimeSpan.FromSeconds(45));
        Assert.True((await Device()).IsOnline);
        server.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await Device()).IsOnline);

        await PollAsync(pc);
        var device = await Device();
        Assert.Equal((true, server.Clock.GetUtcNow().UtcDateTime), (device.IsOnline, device.LastSeenAt));
        // Not written every time.
        Assert.Equal(registered, Stored());

        server.Clock.Advance(TimeSpan.FromMinutes(5));
        await PollAsync(pc);
        Assert.Equal(server.Clock.GetUtcNow().UtcDateTime, Stored());
    }

    public static TheoryData<string, string> InvalidBodies()
    {
        const string device = "/api/device";
        static string Body(string name = "\"PC\"", string system = "\"windows\"", string folders = "[]", string games = "[]") =>
            $$"""{"name":{{name}},"system":{{system}},"folders":{{folders}},"games":{{games}}}""";
        static string Folder(string path, string free = "null", string isDefault = "true") =>
            $$"""{"path":{{path}},"free":{{free}},"isDefault":{{isDefault}}}""";

        var bodies = new TheoryData<string, string>();
        foreach (var body in new[]
                 {
                     "null", "{}", Body(name: "null"), Body(name: "\"  \""), Body(name: $"\"{new string('a', 65)}\""),
                     Body(name: "\"a\\nb\""), Body(system: "\"amiga\""), Body(system: "null"), Body(folders: "null"),
                     Body(folders: "[null]"), Body(folders: $"[{Folder("null")}]"), Body(folders: $"[{Folder("\"\"")}]"),
                     Body(folders: $"[{Folder("\"a\\tb\"")}]"), Body(folders: $"[{Folder($"\"{new string('a', 1001)}\"")}]"),
                     Body(folders: $"[{Folder("\"a\"", "-1")}]"), Body(folders: $"[{Folder("\"a\"", isDefault: "false")}]"),
                     Body(folders: $"[{Folder("\"a\"")},{Folder("\"b\"")}]"),
                     Body(folders: $"[{Folder("\"a\"")},{Folder("\"a\"", isDefault: "false")}]"),
                     Body(folders: $"[{string.Join(',', Enumerable.Range(0, 33).Select(i => Folder($"\"{i}\"", isDefault: i == 0 ? "true" : "false")))}]"),
                     Body(games: "null"),
                     Body(games: $"[{string.Join(',', Enumerable.Range(0, 20_001).Select(_ => $"\"{Guid.Empty}\""))}]"),
                 })
            bodies.Add(device, body);
        foreach (var body in new[]
                 {
                     "null", "{}", """{"state":"fertig","done":0,"total":0}""",
                     """{"state":"loading","done":-1,"total":0}""", """{"state":"loading","done":0,"total":-1}""",
                 })
            bodies.Add("/api/device/orders/" + Guid.Empty, body);
        return bodies;
    }

    [Theory]
    [MemberData(nameof(InvalidBodies), DisableDiscoveryEnumeration = true)]
    public async Task Invalid_bodies_of_the_pc_are_refused(string url, string body)
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        var pc = await SignInPcAsync(server, "Jens");

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await pc.PutAsync(url, content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal((0, 0), Count(server));
    }

    [Fact]
    public async Task An_empty_request_for_an_order_is_refused()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();

        using var nothingContent = new StringContent("null", Encoding.UTF8, "application/json");
        var nothing = await admin.PostAsync("/api/installs", nothingContent, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, nothing.StatusCode);
        using var emptyContent = new StringContent("{}", Encoding.UTF8, "application/json");
        var empty = await admin.PostAsync("/api/installs", emptyContent, Ct);
        Assert.Equal(HttpStatusCode.NotFound, empty.StatusCode);
    }
}
