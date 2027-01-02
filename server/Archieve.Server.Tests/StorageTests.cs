using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Archieve.Server.Tests;

public partial class StorageTests
{
    private const string Url = "/api/manage/storage";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly StorageRules Incremental = new("any", true, 30, null);

    private static readonly byte[] Same = RandomNumberGenerator.GetBytes(4000);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>Stored, so that sizes are predictable. A name that ends in "/" is a folder.</summary>
    private static byte[] Zip(params (string Name, byte[] Content)[] files)
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create))
            foreach (var (name, bytes) in files)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
                if (name.EndsWith('/'))
                    continue;
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        return content.ToArray();
    }

    private static byte[] LinkZip()
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create))
            zip.CreateEntry("verweis").ExternalAttributes = unchecked((int)0xA1FF0000);
        return content.ToArray();
    }

    // .NET cannot write encrypted entries, but the flag in the list of files is what counts.
    private static byte[] EncryptedZip()
    {
        var bytes = Zip(("geheim.bin", Same));
        var entry = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        bytes[entry + 8] |= 1;
        return bytes;
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "Fixtures", name));

    private static string Put(TestServer server, string path, byte[]? content = null, int day = 1)
    {
        var file = Path.Join(server.Games, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content ?? Text(path));
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc));
        return file;
    }

    private static async Task ScanAsync(HttpClient admin)
    {
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
    }

    private static async Task<StorageReport> GetAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<StorageReport>(Url, Ct))!;

    private static async Task<StorageReport> WaitAsync(HttpClient admin)
    {
        while (true)
        {
            var report = await GetAsync(admin);
            if (!report.IsChecking && report.CheckedAt is not null)
                return report;
            await Task.Delay(20, Ct);
        }
    }

    private static async Task<StorageReport> CheckAsync(HttpClient admin, StorageRules rules)
    {
        (await admin.PutAsJsonAsync($"{Url}/rules", rules, Ct)).EnsureSuccessStatusCode();
        return await WaitAsync(admin);
    }

    private static async Task AssignAsync(HttpClient admin, Guid id, string? edition = null)
    {
        (await admin.PutAsJsonAsync($"/api/games/{id}/match", new MatchChange(null, "none"), Ct)).EnsureSuccessStatusCode();
        if (edition is not null)
            (await admin.PutAsJsonAsync($"/api/games/{id}/edition", new EditionChange(edition), Ct)).EnsureSuccessStatusCode();
    }

    private static async Task<Guid> IdAsync(HttpClient admin, string folder) =>
        (await TestServer.ManageAsync(admin)).Games.Single(g => g.Folder == folder).Id;

    private static (string, string, string, string, string?) Short(StorageFinding f) =>
        (f.Title, f.Kind, f.Reason, f.Current, f.Target);

    [Fact]
    public async Task The_defaults_apply_until_rules_are_saved()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();

        var report = await WaitAsync(admin);

        Assert.Equal(new StorageRules("any", false, 30, "{Titel} [{Edition}] ({Jahr})"), report.Rules);
        Assert.Empty(report.Findings);
        Assert.Equal(server.Clock.GetUtcNow().UtcDateTime, report.CheckedAt);
    }

    [Fact]
    public async Task Rules_are_saved_and_read_again()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var rules = new StorageRules("7z", true, 50, "{Jahr} {Titel}");

        Assert.Equal(rules, (await CheckAsync(admin, rules)).Rules);

        var file = Path.Join(server.Data, "storage.json");
        Assert.Equal(rules, new StorageSettings(file, Logger()).Current);
        Assert.Equal(new StorageRules("any", false, 30, null), (await CheckAsync(admin, new("any", false, 30, null))).Rules);
        Assert.Null(new StorageSettings(file, Logger()).Current.FolderPattern);

        foreach (var content in new[] { "kaputt", "null", "{}", """{"format":"rar","minSaving":30}""" })
        {
            await File.WriteAllTextAsync(file, content, Ct);
            Assert.Equal(StorageSettings.Defaults, new StorageSettings(file, Logger()).Current);
        }

        static ILogger<StorageSettings> Logger() => NullLogger<StorageSettings>.Instance;
    }

    [Theory]
    [InlineData("rar", 30, null)]
    [InlineData(null, 30, null)]
    [InlineData("zip", 20, null)]
    [InlineData("any", 30, "")]
    [InlineData("any", 30, "{Jahr}")]
    [InlineData("any", 30, "{Titel} {Titel}")]
    [InlineData("any", 30, "{Titel} {Jahr} {Jahr}")]
    [InlineData("any", 30, "{Titel} {Edition}{Edition}")]
    [InlineData("any", 30, "{Titel} {Genre}")]
    [InlineData("any", 30, "{Titel}}")]
    [InlineData("any", 30, "{Titel}: {Jahr}")]
    [InlineData("any", 30, "a/{Titel}")]
    [InlineData("any", 30, "{Titel}\t")]
    [InlineData("any", 30, ".{Titel}")]
    [InlineData("any", 30, "_{Titel}")]
    [InlineData("any", 30, "{Titel}.")]
    [InlineData("any", 30, "{Titel} ")]
    [InlineData("any", 30, "{Titel} 12345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890")]
    public async Task Invalid_rules_are_refused(string? format, int minSaving, string? pattern)
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();

        var response = await admin.PutAsJsonAsync($"{Url}/rules", new StorageRules(format!, false, minSaving, pattern), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("detail", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(StorageSettings.Defaults, (await GetAsync(admin)).Rules);
    }

    [Fact]
    public async Task Only_admins_see_and_change_the_storage()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");

        foreach (var (client, status) in new[] { (member, HttpStatusCode.Forbidden), (server.CreateClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(status, (await client.GetAsync(Url, Ct)).StatusCode);
            Assert.Equal(status, (await client.PutAsJsonAsync($"{Url}/rules", StorageSettings.Defaults, Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsync($"{Url}/check", null, Ct)).StatusCode);
        }
    }

    [Theory]
    [InlineData("{Titel} [{Edition}] ({Jahr})", "Nordlicht", "Gold", 2019, "Nordlicht [Gold] (2019)")]
    [InlineData("{Titel} [{Edition}] ({Jahr})", "Nordlicht", null, 2019, "Nordlicht (2019)")]
    [InlineData("{Titel} [{Edition}] ({Jahr})", "Nordlicht", "Gold", null, "Nordlicht [Gold]")]
    [InlineData("{Titel} [{Edition}] ({Jahr})", "Nordlicht", "", null, "Nordlicht")]
    [InlineData("{Titel} - {Edition} - {Jahr}", "A", null, 2000, "A - 2000")]
    [InlineData("{Titel} - {Edition}", "A", null, null, "A")]
    [InlineData("{Edition} - {Titel}", "A", null, null, "A")]
    [InlineData("{Titel}, {Edition} ({Jahr})", "A", null, 2000, "A (2000)")]
    [InlineData("{Titel} ({Edition}, {Jahr})", "A", null, 2000, "A (2000)")]
    [InlineData("{Titel} ({Edition}, {Jahr})", "A", "Gold", null, "A (Gold)")]
    [InlineData("{Titel} ({Edition} - {Jahr})", "A", null, null, "A")]
    [InlineData("{Titel}", "Turm: Die Spitze", null, null, "Turm - Die Spitze")]
    [InlineData("{Titel}", "A:B/C\\D|E", null, null, "A - B-C-D-E")]
    [InlineData("{Titel}", "Wer? \"Du\" <*> Spiel™®\u0001", null, null, "Wer Du Spiel")]
    [InlineData("{Titel}", "Ende... ", null, null, "Ende")]
    [InlineData("{Titel}", "._Versteckt", null, null, "Versteckt")]
    [InlineData("{Titel} ({Jahr})", "{Jahr}", null, 2000, "{Jahr} (2000)")]
    [InlineData("{Titel}", "Con", null, null, null)]
    [InlineData("{Titel}", "lpt1.txt", null, null, null)]
    [InlineData("{Titel}", "???", null, null, null)]
    public void Folder_names_follow_the_pattern(string pattern, string title, string? edition, int? year, string? expected) =>
        Assert.Equal(expected, StorageNames.FolderName(pattern, title, edition, year));

    [Fact]
    public void Too_long_folder_names_are_not_proposed() =>
        Assert.Null(StorageNames.FolderName("{Titel}", new string('a', 201), null, null));

    [Theory]
    [InlineData("v1.4")]
    [InlineData("V1.4-Linux")]
    [InlineData("b25839")]
    [InlineData("update-7")]
    [InlineData("v1.0.1o")]
    [InlineData("v2.0-beta1")]
    [InlineData("v1.1-to-v1.2-mac")]
    [InlineData("update-6-to-update-7")]
    public void Names_in_the_scheme_fit(string label) =>
        Assert.Equal(LabelCheck.Fits, StorageNames.CheckLabel(label, "Nordlicht"));

    [Theory]
    [InlineData("1.4", "v1.4")]
    [InlineData("1.4a", "v1.4a")]
    [InlineData("1.3-to-1.4", "v1.3-to-v1.4")]
    [InlineData("v 1.4", "v1.4")]
    [InlineData("Version 1.4", "v1.4")]
    [InlineData("version_1.4", "v1.4")]
    [InlineData("ver. 1.4", "v1.4")]
    [InlineData("v1.3 to v1.4", "v1.3-to-v1.4")]
    [InlineData("v1.3_to_v1.4", "v1.3-to-v1.4")]
    [InlineData("v1.3 - to - v1.4", "v1.3-to-v1.4")]
    [InlineData("1.3 to 1.4 Linux", "v1.3-to-v1.4-linux")]
    [InlineData("v1.4 Linux", "v1.4-linux")]
    [InlineData("v1.4_linux", "v1.4-linux")]
    [InlineData("v1.4 (mac)", "v1.4-mac")]
    [InlineData("v1.4-macos", "v1.4-mac")]
    [InlineData("v1.4-osx", "v1.4-mac")]
    [InlineData("v1.4 windows", "v1.4")]
    [InlineData("v1.4-win", "v1.4")]
    [InlineData("v1.4_win64", "v1.4")]
    [InlineData("Nordlicht 2 v1.4", "v1.4")]
    [InlineData("nordlicht_2_-_1.4", "v1.4")]
    [InlineData("Nordlicht.2-b77", "b77")]
    public void Other_spellings_get_a_suggestion(string label, string expected)
    {
        Assert.Equal(new LabelCheck(expected, false), StorageNames.CheckLabel(label, "Nordlicht 2"));
        Assert.Equal(LabelCheck.Fits, StorageNames.CheckLabel(expected, "Nordlicht 2"));
    }

    [Theory]
    [InlineData("final")]
    [InlineData("update 7")]
    [InlineData("v1.4 neu")]
    [InlineData("1.4-beta")]
    [InlineData("v1_4")]
    [InlineData("v1-to-v2-to-v3")]
    [InlineData("Nordlicht")]
    [InlineData("v1-linux-to-v2")]
    public void Other_names_are_unclear(string label) =>
        Assert.Equal(new LabelCheck(null, true), StorageNames.CheckLabel(label, "Nordlicht"));

    [Theory]
    [InlineData("v1.4", "v1.4", null, "windows")]
    [InlineData("1.3 to 1.4 (mac)", "v1.4", "v1.3", "mac")]
    [InlineData("Version 2 Linux", "v2", null, "linux")]
    public void A_suggested_name_is_read_as_meant(string label, string version, string? from, string system)
    {
        var suggestion = StorageNames.CheckLabel(label).Suggestion ?? label;
        Assert.Equal((version, from, system), GamePackages.ParseLabel(suggestion));
    }

    [Fact]
    public async Task Folders_are_compared_with_the_pattern()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht_(2019)/v1.zip");
        Put(server, "hafen (2001)/v1.zip");
        Put(server, "Insel/v1.zip");
        Put(server, "Zwilling_A/v1.zip");
        Put(server, "Zwilling__A/v1.zip");
        Put(server, "Ma\u0308rchen/v1.zip");
        Put(server, "Offen_Noch/v1.zip");
        Put(server, "Einzel_Archiv.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        foreach (var folder in new[] { "Nordlicht_(2019)", "hafen (2001)", "Insel", "Zwilling_A", "Zwilling__A", "Ma\u0308rchen" })
            await AssignAsync(admin, await IdAsync(admin, folder), folder == "Insel" ? "Gold" : null);
        await AssignAsync(admin, await IdAsync(admin, "Einzel_Archiv.zip"));
        // Something else already has the name.
        Put(server, "INSEL [Gold]");

        var findings = (await CheckAsync(admin, StorageSettings.Defaults)).Findings;

        Assert.Equal(
            [
                ("Insel", "folder", "taken", "Insel", "Insel [Gold]"),
                ("Nordlicht", "folder", "pattern", "Nordlicht_(2019)", "Nordlicht (2019)"),
                ("Zwilling A", "folder", "taken", "Zwilling_A", "Zwilling A"),
                ("Zwilling A", "folder", "taken", "Zwilling__A", "Zwilling A"),
            ],
            findings.Select(Short).OrderBy(f => f.Item1).ThenBy(f => f.Item4, StringComparer.Ordinal));
        Assert.All(findings, f => Assert.Null(f.System));
        Assert.Empty((await CheckAsync(admin, StorageSettings.Defaults with { FolderPattern = null })).Findings);
    }

    [Fact]
    public async Task A_renamed_folder_keeps_title_edition_and_year()
    {
        await using var server = new TestServer();
        string[] folders = ["Alte_Stadt", "Nordlicht_(2019)", "Hafen_", "Insel__(2003)", "Turm: Spitze"];
        string?[] editions = [null, "Remastered", "Remastered", "Gold Edition", null];
        if (OperatingSystem.IsWindows())
            (folders, editions) = (folders[..4], editions[..4]);
        foreach (var folder in folders)
            Put(server, folder + "/v1.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        for (var i = 0; i < folders.Length; i++)
            await AssignAsync(admin, await IdAsync(admin, folders[i]), editions[i]);
        var before = (await TestServer.AllGamesAsync(admin)).Games.OrderBy(g => g.Id)
            .Select(g => (g.Id, g.Title, g.Edition, g.Year)).ToList();
        var findings = (await CheckAsync(admin, StorageSettings.Defaults)).Findings;
        Assert.Equal(folders.Length, findings.Count);

        foreach (var finding in findings)
            Directory.Move(Path.Join(server.Games, finding.Current), Path.Join(server.Games, finding.Target!));
        await ScanAsync(admin);

        Assert.Equal(before, (await TestServer.AllGamesAsync(admin)).Games.OrderBy(g => g.Id)
            .Select(g => (g.Id, g.Title, g.Edition, g.Year)));
        Assert.Empty((await WaitAsync(admin)).Findings);
    }

    [Fact]
    public async Task Names_of_versions_are_checked()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/1.0.zip");
        Put(server, "Nordlicht/Nordlicht 1.0 to 1.1.7z");
        Put(server, "Nordlicht/Version 2/spiel.exe");
        Put(server, "Nordlicht/neu.zip");
        Put(server, "Nordlicht/v3 Linux.zip");
        Put(server, "Nordlicht/v3_linux.zip");
        Put(server, "Nordlicht/v4 (mac).zip");
        Put(server, "Nordlicht/v5 win.zip");
        Put(server, "Nordlicht/v5.zip");
        Put(server, "Lose/spiel.exe");
        Put(server, "Allein 1.0.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        var findings = (await CheckAsync(admin, new("any", false, 30, null))).Findings.Where(f => f.Kind == "name");

        Assert.Equal(
            [
                ("1.0.zip", "schema", "v1.0.zip", "windows"),
                ("neu.zip", "unclear", null, "windows"),
                ("Nordlicht 1.0 to 1.1.7z", "schema", "v1.0-to-v1.1.7z", "windows"),
                ("v3 Linux.zip", "taken", "v3-linux.zip", "windows"),
                ("v3_linux.zip", "taken", "v3-linux.zip", "windows"),
                ("v4 (mac).zip", "schema", "v4-mac.zip", "windows"),
                ("v5 win.zip", "taken", "v5.zip", "windows"),
                ("Version 2", "schema", "v2", "windows"),
            ],
            findings.Select(f => (f.Current, f.Reason, f.Target, f.System!)));
    }

    [Fact]
    public async Task Packages_in_another_format_are_listed()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/1.0.zip");
        Put(server, "Nordlicht/v2.7z");
        Put(server, "Nordlicht/v3/spiel.exe");
        Put(server, "Nordlicht/gog-4.zip");
        Put(server, "Lose/spiel.exe");
        Put(server, "Disc/spiel.iso");
        Put(server, "Allein.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        async Task<List<(string, string, string?)>> FormatsAsync(string format)
        {
            var findings = (await CheckAsync(admin, new(format, false, 30, null))).Findings.Where(f => f.Kind == "format").ToList();
            Assert.All(findings, f => Assert.Equal(("format", null), (f.Reason, f.TargetSize)));
            return [.. findings.Select(f => (f.Title, f.Current, f.Target))];
        }

        Assert.Equal(
            [("Lose", "", null), ("Nordlicht", "1.0.zip", "v1.0.7z"), ("Nordlicht", "gog-4.zip", "gog-4.7z"), ("Nordlicht", "v3", "v3.7z")],
            await FormatsAsync("7z"));
        // A folder "gog-4" would not be seen as a version.
        Assert.Equal(
            [("Nordlicht", "1.0.zip", "v1.0"), ("Nordlicht", "gog-4.zip", null), ("Nordlicht", "v2.7z", "v2")],
            await FormatsAsync("folder"));
        Assert.Empty(await FormatsAsync("any"));
    }

    [Fact]
    public async Task Updates_without_their_base_are_noted()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/v1.zip");
        Put(server, "Nordlicht/v2-to-v3.zip");
        Put(server, "Nordlicht/v3-to-v4.zip");
        Put(server, "Nordlicht/v1-to-v2-linux.zip");
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        var findings = (await CheckAsync(admin, new("any", false, 30, null))).Findings;

        Assert.Equal(
            [("v1-to-v2-linux.zip", "v1", "linux"), ("v2-to-v3.zip", "v2", "windows"), ("v3-to-v4.zip", "v3", "windows")],
            findings.Select(f => (f.Current, f.Target!, f.System!)));
        Assert.All(findings, f => Assert.Equal(("note", "baseMissing"), (f.Kind, f.Reason)));
    }

    [Fact]
    public async Task Complete_versions_are_offered_as_updates()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/v1.0.zip", Zip(("daten/gross.bin", Same), ("a.txt", Text("eins")), ("weg.txt", Text("weg"))), 1);
        var second = Zip(("Daten/Gross.bin", Same), ("a.txt", Text("zwei")), ("neu.txt", Text("neu!!")));
        Put(server, "Nordlicht/v1.1.zip", second, 2);
        // The update removes a file, so the next version does not have to.
        Put(server, "Nordlicht/v1.1-to-v1.2.zip", Zip((".archieve-deleted.txt", Text("neu.txt\r\n")), ("b.txt", Text("b"))), 3);
        var third = Zip(("daten/gross.bin", Same), ("a.txt", Text("zwei")), ("b.txt", Text("b")));
        Put(server, "Nordlicht/v1.3.zip", third, 4);
        // A folder has no checksums, so size and time decide.
        var folder = Put(server, "Nordlicht/v1.4/daten/gross.bin", Same);
        File.SetLastWriteTimeUtc(folder, new DateTime(2026, 1, 1, 12, 0, 1, DateTimeKind.Utc));
        Put(server, "Nordlicht/v1.4/a.txt", Text("vier"), 5);
        Put(server, "Nordlicht/v1.4/b.txt", Text("b"), 5);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        var findings = (await CheckAsync(admin, Incremental)).Findings.Where(f => f.Kind == "update").ToList();

        Assert.Equal(["v1.1.zip", "v1.3.zip", "v1.4"], findings.Select(f => f.Current));
        var update = findings[0];
        Assert.Equal(("convertible", "v1.0-to-v1.1.zip", 2, 1), (update.Reason, update.Target, update.Changed, update.Deleted));
        Assert.Equal((second.Length, 9L), (update.Size, update.TargetSize));
        Assert.Equal((int)((second.Length - 9) * 100L / second.Length), update.Saving);
        Assert.Equal(("v1.2-to-v1.3.zip", 0, 0, 0L, 100), (findings[1].Target, findings[1].Changed, findings[1].Deleted, findings[1].TargetSize, findings[1].Saving));
        // "a.txt" has changed and "b.txt" has another time than in the ZIP.
        Assert.Equal(("v1.3-to-v1.4", 2, 0, 5L), (findings[2].Target, findings[2].Changed, findings[2].Deleted, findings[2].TargetSize));

        var targets = (await CheckAsync(admin, Incremental with { Format = "7z" })).Findings.Where(f => f.Kind == "update");
        Assert.Equal(["v1.0-to-v1.1.7z", "v1.2-to-v1.3.7z", "v1.3-to-v1.4.7z"], targets.Select(f => f.Target));
        Assert.DoesNotContain((await CheckAsync(admin, Incremental with { Incremental = false })).Findings, f => f.Kind == "update");
    }

    [Fact]
    public async Task Versions_are_only_compared_once_their_names_fit()
    {
        await using var server = new TestServer();
        var oldest = Put(server, "Nordlicht/1.0.zip", Zip(("a.bin", Same)), 1);
        Put(server, "Nordlicht/v1.2.zip", Zip(("a.bin", Same), ("b.txt", Text("b"))), 2);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        var findings = (await CheckAsync(admin, Incremental)).Findings;

        Assert.Equal([("Nordlicht", "name", "schema", "1.0.zip", "v1.0.zip")], findings.Select(Short));

        File.Move(oldest, Path.Join(server.Games, "Nordlicht", "v1.0.zip"));
        (await admin.PostAsync($"{Url}/check", null, Ct)).EnsureSuccessStatusCode();
        findings = (await WaitAsync(admin)).Findings;

        Assert.Equal([("Nordlicht", "update", "convertible", "v1.2.zip", "v1.0-to-v1.2.zip")], findings.Select(Short));
    }

    [Fact]
    public async Task Seven_zips_are_compared_by_their_lists()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/v1.7z", Fixture("storage-v1.7z"), 1);
        Put(server, "Nordlicht/v1-to-v2.7z", Fixture("storage-v1-to-v2.7z"), 2);
        Put(server, "Nordlicht/v3.7z", Fixture("storage-v3.7z"), 3);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        var finding = Assert.Single((await CheckAsync(admin, Incremental)).Findings);

        // The same files as after the update, which has removed one.
        Assert.Equal(("update", "v2-to-v3.7z", 0, 0, 100), (finding.Kind, finding.Target, finding.Changed, finding.Deleted, finding.Saving));

        File.Delete(Path.Join(server.Games, "Nordlicht", "v1-to-v2.7z"));
        (await admin.PostAsync($"{Url}/check", null, Ct)).EnsureSuccessStatusCode();
        finding = Assert.Single((await WaitAsync(admin)).Findings);
        // "change.txt" and "neu.txt" are 9 of 4009 bytes.
        var size = new FileInfo(Path.Join(server.Games, "Nordlicht", "v3.7z")).Length;
        Assert.Equal(("v1-to-v3.7z", 2, 1, 9 * size / 4009), (finding.Target, finding.Changed, finding.Deleted, finding.TargetSize));
    }

    [Fact]
    public async Task What_no_update_can_express_is_noted()
    {
        await using var server = new TestServer();
        void Game(string name, byte[] second, byte[]? first = null)
        {
            Put(server, $"{name}/v1.zip", first ?? Zip(("a.bin", Same), ("alt/", [])), 1);
            Put(server, $"{name}/v2.zip", second, 2);
        }
        Game("Gleich", Zip(("a.bin", Same), ("alt/", [])));
        Game("Klein", Zip(("b.bin", RandomNumberGenerator.GetBytes(4000))));
        Game("Leerer Ordner", Zip(("a.bin", Same), ("neu/", [])));
        Game("Schreibweise", Zip(("a.bin", Same), ("A.bin", Same)));
        Game("Verweis", LinkZip());
        Game("Verschluesselt", EncryptedZip());
        Game("Kaputt", Text("kein Archiv"));
        Put(server, "Geheim/v1.7z", Fixture("storage-v1.7z"), 1);
        Put(server, "Geheim/v2.7z", Fixture("storage-secret.7z"), 2);
        Put(server, "Doppelt/v1.zip", Zip(("a.bin", Same)), 1);
        Put(server, "Doppelt/v2.zip", Zip(("a.bin", Same)), 2);
        Put(server, "Doppelt/v1-to-v2.zip", Zip(("b.bin", Same)), 3);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);

        var findings = (await CheckAsync(admin, Incremental)).Findings;

        Assert.Equal(
            [
                ("Gleich", "update", "convertible", "v2.zip", "v1-to-v2.zip"),
                ("Doppelt", "note", "redundant", "v2.zip", null),
                ("Geheim", "note", "notPossible", "v2.7z", null),
                ("Kaputt", "note", "unreadable", "v2.zip", null),
                ("Klein", "note", "smallSaving", "v2.zip", null),
                ("Leerer Ordner", "note", "notPossible", "v2.zip", null),
                ("Schreibweise", "note", "notPossible", "v2.zip", null),
                ("Verschluesselt", "note", "notPossible", "v2.zip", null),
                ("Verweis", "note", "notPossible", "v2.zip", null),
            ],
            findings.Select(Short));
        Assert.InRange(findings.Single(f => f.Reason == "smallSaving").Saving!.Value, 0, 9);
    }

    [Fact]
    public async Task A_check_changes_nothing_in_the_games_folders()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht_X/v1.0.zip", Zip(("a.bin", Same)), 1);
        Put(server, "Nordlicht_X/v1.1.zip", Zip(("a.bin", Same), ("b.txt", Text("b"))), 2);
        Put(server, "Nordlicht_X/v1.2/a.bin", Same, 3);
        Put(server, "Nordlicht_X/1.0-linux.zip", Zip(("a.bin", Same)), 4);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        await AssignAsync(admin, await IdAsync(admin, "Nordlicht_X"));
        await TestServer.WaitForBackgroundAsync(admin);
        var rules = new StorageRules("7z", true, 10, "{Titel}");
        await CheckAsync(admin, rules);

        List<(string, long, DateTime)> Snapshot() =>
            [.. new DirectoryInfo(server.Games).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                .Select(e => (e.FullName, e is FileInfo f ? f.Length : 0, e.LastWriteTimeUtc))
                .OrderBy(e => e.FullName, StringComparer.Ordinal)];
        var before = Snapshot();
        server.Clock.Advance(TimeSpan.FromMinutes(1));
        (await admin.PostAsync($"{Url}/check", null, Ct)).EnsureSuccessStatusCode();
        var report = await WaitAsync(admin);

        Assert.Equal(before, Snapshot());
        // Four versions are not 7z, one of them becomes an update.
        Assert.Equal(["folder", "name", "update", "format", "format", "format", "note"], report.Findings.Select(f => f.Kind));
    }

    [Fact]
    public async Task A_scan_is_followed_by_a_check_and_unreachable_games_are_left_out()
    {
        await using var server = new TestServer();
        Put(server, "Nordlicht/1.zip");
        var other = Directory.CreateDirectory(Path.Join(server.MoreGames, "platte", "Hafen")).FullName;
        await File.WriteAllTextAsync(Path.Join(other, "2.zip"), "x", Ct);
        var admin = await server.CreateAdminAsync();
        await CheckAsync(admin, new("any", false, 30, null));

        await ScanAsync(admin);
        Assert.Equal(["2.zip", "1.zip"], (await WaitAsync(admin)).Findings.Select(f => f.Current));

        // Not scanned again, so the games are still known.
        Directory.Delete(server.MoreGames, recursive: true);
        Directory.Delete(Path.Join(server.Games, "Nordlicht"), recursive: true);
        (await admin.PostAsync($"{Url}/check", null, Ct)).EnsureSuccessStatusCode();
        var finding = Assert.Single((await WaitAsync(admin)).Findings);
        Assert.Equal(("Nordlicht", "note", "unreadable", "Nordlicht", null), Short(finding));
    }

    [Fact]
    public async Task Rules_changed_during_a_check_apply_to_a_new_one()
    {
        using var block = new BlockingLog("cannot be looked into");
        await using var server = new TestServer(logs: block);
        Put(server, "Nordlicht/v1.zip", Text("kein Archiv"), 1);
        Put(server, "Nordlicht/v2.zip", Text("auch keins"), 2);
        var admin = await server.CreateAdminAsync();
        await ScanAsync(admin);
        await WaitAsync(admin);

        (await admin.PutAsJsonAsync($"{Url}/rules", Incremental, Ct)).EnsureSuccessStatusCode();
        await block.Reached.WaitAsync(Ct);
        var during = await GetAsync(admin);
        var changed = await admin.PutAsJsonAsync($"{Url}/rules", new StorageRules("7z", false, 30, null), Ct);
        var after = (await changed.Content.ReadFromJsonAsync<StorageReport>(Ct))!;
        block.Release();

        // Nothing that the rules before have found counts.
        Assert.Equal((true, null, 0), (during.IsChecking, during.CheckedAt, during.Findings.Count));
        Assert.Equal((true, null, 0), (after.IsChecking, after.CheckedAt, after.Findings.Count));
        var report = await WaitAsync(admin);
        Assert.Equal("7z", report.Rules.Format);
        Assert.Equal(["format", "format"], report.Findings.Select(f => f.Kind));
    }

    /// <summary>Holds up whoever logs this message, until released.</summary>
    private sealed class BlockingLog(string message) : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        public Task Reached => _reached.Task;

        public void Release() => _released.Set();

        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            if (!format(state, e).Contains(message))
                return;
            _reached.TrySetResult();
            _released.Wait(TimeSpan.FromSeconds(30));
        }

        // The server disposes it while a test may still need it.
        public void Dispose()
        {
        }
    }
}
