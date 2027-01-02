using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Xunit;

namespace Archieve.Server.Tests;

public class AdminTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> RegisterAsync(TestServer server, string token, string name) =>
        server.CreateClient().PostAsJsonAsync("/api/register", new RegisterRequest(token, name, TestServer.Password), Ct);

    [Fact]
    public async Task Invite_creates_one_normal_user()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var invite = await TestServer.InviteAsync(admin);

        // A taken name must not use up the invite.
        Assert.Equal(HttpStatusCode.Conflict, (await RegisterAsync(server, invite.Token, "jens")).StatusCode);

        var response = await RegisterAsync(server, invite.Token, "Mia");
        Assert.False((await response.Content.ReadFromJsonAsync<UserInfo>(Ct))!.IsAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await RegisterAsync(server, invite.Token, "Tom")).StatusCode);
    }

    [Fact]
    public async Task Invites_can_expire_and_be_revoked()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();

        var revoked = await TestServer.InviteAsync(admin);
        await admin.DeleteAsync($"/api/invites/{revoked.Id}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await RegisterAsync(server, revoked.Token, "Mia")).StatusCode);

        var expired = await TestServer.InviteAsync(admin);
        Assert.Single((await admin.GetFromJsonAsync<List<InviteInfo>>("/api/invites", Ct))!);
        server.Clock.Advance(AdminEndpoints.InviteLifetime + TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.NotFound, (await RegisterAsync(server, expired.Token, "Mia")).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<InviteInfo>>("/api/invites", Ct))!);
    }

    [Theory]
    [InlineData("GET", "/api/users")]
    [InlineData("GET", "/api/invites")]
    [InlineData("POST", "/api/invites")]
    [InlineData("POST", "/api/library/scan")]
    [InlineData("DELETE", "/api/users/00000000-0000-0000-0000-000000000001")]
    public async Task Admin_area_is_closed_to_everyone_else(string method, string url)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");

        using var memberRequest = new HttpRequestMessage(new HttpMethod(method), url);
        var asMember = await member.SendAsync(memberRequest, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, asMember.StatusCode);
        using var strangerRequest = new HttpRequestMessage(new HttpMethod(method), url);
        var asStranger = await server.CreateClient().SendAsync(strangerRequest, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, asStranger.StatusCode);
    }

    [Fact]
    public async Task Role_changes_and_deletion_take_effect_at_once()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, user) = await server.CreateMemberAsync(admin, "Mia");

        await admin.PutAsJsonAsync($"/api/users/{user.Id}/role", new RoleChange(true), Ct);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync("/api/users", Ct)).StatusCode);

        await admin.DeleteAsync($"/api/users/{user.Id}", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/users", Ct)).StatusCode);
    }

    [Fact]
    public async Task Admins_cannot_remove_themselves()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var me = (await admin.GetFromJsonAsync<Status>("/api/status", Ct))!.User!;

        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/users/{me.Id}", Ct)).StatusCode);
        var demote = await admin.PutAsJsonAsync($"/api/users/{me.Id}/role", new RoleChange(false), Ct);
        Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);
    }

    [Fact]
    public async Task Unknown_api_addresses_do_not_return_the_web_page()
    {
        await using var server = new TestServer();
        var response = await server.CreateClient().GetAsync("/api/gibtesnicht", Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
