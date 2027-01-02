using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Archieve.Server.Api;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Archieve.Server.Tests;

public class ClientTests
{
    private const string Name = "Archieve_0.1.0_x64-setup.exe";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Put(TestServer server, string name, byte[] bytes, int day = 1)
    {
        Directory.CreateDirectory(server.Client);
        var file = Path.Join(server.Client, name);
        File.WriteAllBytes(file, bytes);
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc));
    }

    private static async Task<HttpClient> MemberAsync(TestServer server)
    {
        var admin = await server.CreateAdminAsync();
        return (await server.CreateMemberAsync(admin, "Mia")).Client;
    }

    private static async Task AssertNoInstallerAsync(HttpClient member)
    {
        Assert.Null((await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct))!.Installer);
        var response = await member.GetAsync("/api/client/installer", Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct);
        Assert.Equal("Dieser Server hat keinen Installer für den Windows-Client.", problem!.Detail);
    }

    [Fact]
    public async Task A_member_sees_and_downloads_the_installer()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        byte[] bytes = [1, 2, 3, 4, 5];
        Put(server, Name, bytes);

        var info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);
        Assert.Equal(new ClientInstaller(Name, bytes.Length), info!.Installer);

        var response = await member.GetAsync("/api/client/installer", Ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(Name, response.Content.Headers.ContentDisposition.FileName);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task The_newest_installer_wins_and_other_files_are_not_offered()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        Put(server, "notizen.txt", [1], day: 20);
        Put(server, "anderes.exe", [2], day: 21);
        await AssertNoInstallerAsync(member);

        Put(server, "Archieve_0.2.0_x64-setup.exe", [3, 3], day: 2);
        Put(server, Name, [4], day: 1);

        var info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);
        Assert.Equal("Archieve_0.2.0_x64-setup.exe", info!.Installer!.Name);
        Assert.Equal(new byte[] { 3, 3 }, await member.GetByteArrayAsync("/api/client/installer", Ct));
    }

    [Fact]
    public async Task An_empty_or_missing_folder_means_no_installer()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        Assert.False(Directory.Exists(server.Client));
        await AssertNoInstallerAsync(member);

        Directory.CreateDirectory(server.Client);
        await AssertNoInstallerAsync(member);
    }

    [Fact]
    public async Task The_signature_comes_with_the_installer()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        const string signature = "untrusted comment: test\nabc\ntrusted comment: archieve-client\ndef\n";
        Put(server, Name, [1]);
        Put(server, Name + ".minisig", Encoding.UTF8.GetBytes(signature), day: 2);

        var info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);

        Assert.Equal(Name, info!.Installer!.Name);
        Assert.Equal(signature, info.Signature);
    }

    [Fact]
    public async Task An_installer_without_a_signature_is_offered_anyway()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        Put(server, Name, [1]);

        var info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);

        Assert.Equal(Name, info!.Installer!.Name);
        Assert.Null(info.Signature);
    }

    [Theory]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public async Task A_signature_larger_than_4_KB_is_left_out(int size, bool kept)
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        var signature = new string('a', size);
        Put(server, Name, [1]);
        Put(server, Name + ".minisig", Encoding.UTF8.GetBytes(signature));

        var info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);

        Assert.Equal(Name, info!.Installer!.Name);
        Assert.Equal(kept ? signature : null, info.Signature);
    }

    [Fact]
    public async Task The_signature_belongs_to_the_chosen_installer()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        const string newer = "Archieve_0.2.0_x64-setup.exe";
        Put(server, Name, [1], day: 1);
        Put(server, Name + ".minisig", "old"u8.ToArray(), day: 3);
        Put(server, newer, [2], day: 2);

        var info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);
        Assert.Equal(newer, info!.Installer!.Name);
        Assert.Null(info.Signature);

        Put(server, newer + ".minisig", "new"u8.ToArray());

        info = await member.GetFromJsonAsync<ClientInfo>("/api/client", Ct);
        Assert.Equal("new", info!.Signature);
    }

    [Fact]
    public async Task A_download_can_go_on_where_it_stopped()
    {
        await using var server = new TestServer();
        var member = await MemberAsync(server);
        Put(server, Name, [1, 2, 3, 4, 5]);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/client/installer");
        request.Headers.Range = new RangeHeaderValue(2, null);

        var response = await member.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(new byte[] { 3, 4, 5 }, await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task Nobody_gets_it_without_signing_in()
    {
        await using var server = new TestServer();
        await server.CreateAdminAsync();
        Put(server, Name, [1]);
        var stranger = server.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/client", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/client/installer", Ct)).StatusCode);
    }
}
