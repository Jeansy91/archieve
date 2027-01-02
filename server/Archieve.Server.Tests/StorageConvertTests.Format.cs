using System.Net;
using System.Net.Http.Json;
using Archieve.Server.Api;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Xunit;

namespace Archieve.Server.Tests;

// Changing the format of a version: 7z, ZIP and unpacked folder.
public partial class StorageConvertTests
{
    private static readonly string[] EmptyFolders = ["leer", "daten/Höfe ü/tief und leer"];

    /// <summary>A version with files and with empty folders.</summary>
    private static string PutWithFolders(
        TestServer server, string version, string format, Dictionary<string, byte[]> files, int day = 1, bool empty = true)
    {
        var source = Directory.CreateTempSubdirectory("archieve-source-");
        WriteFiles(source.FullName, files, day);
        foreach (var folder in empty ? EmptyFolders : [])
            Directory.CreateDirectory(Path.Join(source.FullName, folder));
        var name = format == "folder" ? version : $"{version}.{format}";
        var target = GamePath(server, name);
        Directory.CreateDirectory(GamePath(server));
        if (format == "folder")
            Directory.Move(source.FullName, target);
        else
        {
            Run(source.FullName, "a", format == "7z" ? "-t7z" : "-tzip", target, ".");
            File.SetLastWriteTimeUtc(target, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc));
            source.Delete(recursive: true);
        }
        return name;
    }

    /// <summary>Runs `check` on the unpacked content of a package.</summary>
    private static void Unpacked(TestServer server, string package, Action<string> check)
    {
        var path = GamePath(server, package);
        if (Directory.Exists(path))
        {
            check(path);
            return;
        }
        var unpacked = Directory.CreateTempSubdirectory("archieve-unpacked-");
        Run(unpacked.FullName, "x", "-y", path);
        check(unpacked.FullName);
        unpacked.Delete(recursive: true);
    }

    private static string[] EmptyIn(string folder) =>
        [.. Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories)
            .Where(d => !Directory.EnumerateFileSystemEntries(d).Any())
            .Select(d => Path.GetRelativePath(folder, d).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    private static async Task<StorageReport> CheckedAsync(HttpClient admin, string format, bool incremental = false)
    {
        (await admin.PutAsJsonAsync($"{Url}/rules", new StorageRules(format, incremental, 10, null), Ct)).EnsureSuccessStatusCode();
        return await WaitAsync(admin, r => !r.IsChecking && r.CheckedAt is not null);
    }

    private static async Task<List<GameVersion>> VersionsAsync(HttpClient admin, Guid game) =>
        (await admin.GetFromJsonAsync<GameContent>($"/api/games/{game}/versions?all=true", Ct))!.Versions;

    [Theory]
    [InlineData("7z", "zip")]
    [InlineData("7z", "folder")]
    [InlineData("zip", "7z")]
    [InlineData("zip", "folder")]
    [InlineData("folder", "7z")]
    [InlineData("folder", "zip")]
    public async Task A_version_changes_its_format_and_can_be_restored(string source, string target)
    {
        await using var server = new TestServer();
        var files = New();
        var name = PutWithFolders(server, "v1.2", source, files, day: 3, empty: target != "folder");
        var admin = await ScanAsync(server);
        var original = StorageOriginals.StampsOf(GamePath(server, name));
        var finding = Assert.Single((await CheckedAsync(admin, target)).Findings, f => f.Kind == "format");
        var wanted = target == "folder" ? "v1.2" : $"v1.2.{target}";
        Assert.Equal((name, wanted, true), (finding.Current, finding.Target, finding.CanConvert));
        var before = await VersionsAsync(admin, finding.GameId);
        (await admin.PutAsJsonAsync($"/api/games/{finding.GameId}/versions/hidden",
            new HiddenVersionsChange([new HiddenVersion("windows", "v1.2")]), Ct)).EnsureSuccessStatusCode();

        await ConvertAsync(admin, finding);
        var report = await FinishedAsync(admin);

        var job = Assert.Single(report.Jobs);
        Assert.Equal((null, "done", "format"), (job.Message, job.State, job.Kind));
        Assert.Equal(StorageOriginals.StampsOf(GamePath(server, wanted)).Sum(s => s.Size), job.NewSize);
        Assert.DoesNotContain(report.Findings, f => f.Kind == "format");
        Assert.False(Path.Exists(GamePath(server, name)));
        Assert.Equal(original, StorageOriginals.StampsOf(GamePath(server, $".archieve/originals/{name}")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve/work")));
        var time = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        if (target != "folder")
            Assert.Equal(time, File.GetLastWriteTimeUtc(GamePath(server, wanted)));
        Unpacked(server, wanted, folder =>
        {
            AssertSame(files, Read(folder));
            Assert.Equal(target == "folder" ? [] : EmptyFolders.Order(StringComparer.Ordinal), EmptyIn(folder));
            Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Join(folder, "start.sh")));
            if (!OperatingSystem.IsWindows())
                Assert.True(File.GetUnixFileMode(Path.Join(folder, "start.sh")).HasFlag(UnixFileMode.UserExecute));
        });
        // The same version for the clients, still hidden.
        var now = Assert.Single(await VersionsAsync(admin, finding.GameId));
        Assert.Equal(
            (before[0].Version, before[0].System, false, wanted),
            (now.Version, now.System, now.IsOffered, Assert.Single(now.Packages)));

        var restored = await RestoreAsync(admin, Assert.Single(await OriginalsAsync(admin)));

        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(original, StorageOriginals.StampsOf(GamePath(server, name)));
        Assert.False(Path.Exists(GamePath(server, wanted)));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task An_archive_with_empty_folders_is_not_unpacked()
    {
        await using var server = new TestServer();
        PutWithFolders(server, "v1.2", "7z", New());
        var admin = await ScanAsync(server);

        await ConvertAsync(admin, Assert.Single((await CheckedAsync(admin, "folder")).Findings, f => f.Kind == "format"));

        Assert.Contains("leere Ordner", Assert.Single((await FinishedAsync(admin)).Jobs).Message);
        Assert.True(File.Exists(GamePath(server, "v1.2.7z")));
    }

    [Theory]
    [InlineData("zip", "7z")]
    [InlineData("zip", "folder")]
    [InlineData("folder", "zip")]
    public async Task An_update_keeps_its_list_of_deleted_files_byte_for_byte(string source, string target)
    {
        await using var server = new TestServer();
        // With a mark and Windows line ends, which writing it anew would lose.
        var list = Text("\uFEFFweg.txt\r\nalt\\auch weg.txt\r\n");
        PutWithFolders(server, "v1.1", target, Old());
        var name = Put(server, "v1.1-to-v1.2", source, new() { [DeletionList] = list, ["neu.txt"] = Text("neu") }, day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single((await CheckedAsync(admin, target)).Findings, f => f.Kind == "format");
        Assert.Equal((name, true), (finding.Current, finding.CanConvert));

        await ConvertAsync(admin, finding);
        var job = Assert.Single((await FinishedAsync(admin)).Jobs);

        Assert.Equal((null, "done"), (job.Message, job.State));
        Unpacked(server, finding.Target!, folder => Assert.Equal(list, File.ReadAllBytes(Path.Join(folder, DeletionList))));
    }

    [Fact]
    public async Task A_complete_version_with_a_list_of_deleted_files_keeps_its_format()
    {
        await using var server = new TestServer();
        var files = New();
        files[DeletionList] = Text("meins");
        Put(server, "v1.2", "zip", files);
        var admin = await ScanAsync(server);

        await ConvertAsync(admin, Assert.Single((await CheckedAsync(admin, "7z")).Findings, f => f.Kind == "format"));

        Assert.Contains("enthält selbst", Assert.Single((await FinishedAsync(admin)).Jobs).Message);
        Assert.True(File.Exists(GamePath(server, "v1.2.zip")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Theory]
    // Outside the scheme.
    [InlineData("1.2.zip", "7z", "v1.2.7z")]
    // No folder of this name would count as a version.
    [InlineData("alpha1.zip", "folder", null)]
    // Something else has the name already.
    [InlineData("v1.2.zip", "7z", "v1.2.7z")]
    public async Task What_cannot_be_converted_is_marked_and_refused(string name, string format, string? target)
    {
        await using var server = new TestServer();
        Put(server, Path.GetFileNameWithoutExtension(name), "zip", New());
        if (name == "v1.2.zip")
            Put(server, "v1.2", "7z", New());
        var admin = await ScanAsync(server);

        var finding = Assert.Single((await CheckedAsync(admin, format)).Findings, f => f.Kind == "format");
        Assert.Equal((name, target, false), (finding.Current, finding.Target, finding.CanConvert));
        await ConvertAsync(admin, finding with { Target = target ?? "alpha1" });
        var report = await FinishedAsync(admin);

        Assert.Contains("geändert", Assert.Single(report.Jobs).Message);
        Assert.True(File.Exists(GamePath(server, name)));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task What_becomes_an_update_has_no_finding_about_its_format()
    {
        await using var server = new TestServer();
        var after = New();
        Put(server, "v1.1", "zip", Old());
        Put(server, "v1.2", "zip", after, day: 2);
        var admin = await ScanAsync(server);

        var findings = (await CheckedAsync(admin, "7z", incremental: true)).Findings;

        Assert.Equal(
            [("update", "v1.2.zip", "v1.1-to-v1.2.7z", true), ("format", "v1.1.zip", "v1.1.7z", true)],
            findings.Where(f => f.Kind is "update" or "format").Select(f => (f.Kind, f.Current, f.Target!, f.CanConvert)));

        await ConvertAsync(admin, findings.Single(f => f.Kind == "format") with { Current = "v1.2.zip", Target = "v1.2.7z" });
        Assert.Contains("geändert", Assert.Single((await FinishedAsync(admin)).Jobs).Message);

        // Both at once: the older version changes first and the update builds on it.
        (await admin.PostAsync($"{Url}/jobs/clear", null, Ct)).EnsureSuccessStatusCode();
        await ConvertAsync(admin, [.. findings.Where(f => f.Kind is "update" or "format")]);
        var report = await FinishedAsync(admin);

        Assert.Equal(
            [("format", null, "done"), ("convert", null, "done")], report.Jobs.Select(j => (j.Kind, j.Message, j.State)));
        AssertSame(after, Install(server, "v1.1.7z", "v1.1-to-v1.2.7z"));
    }

    [Fact]
    public async Task An_older_original_still_restores_after_the_update_changed_its_format()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "7z", Old());
        var after = New();
        Put(server, "v1.2", "7z", after, day: 2);
        var admin = await ScanAsync(server);
        await ConvertAsync(admin, Assert.Single(await ProposeAsync(admin)));
        await FinishedAsync(admin);
        var format = Assert.Single(
            (await CheckedAsync(admin, "zip")).Findings, f => f is { Kind: "format", Current: "v1.1-to-v1.2.7z" });
        await ConvertAsync(admin, format);
        await FinishedAsync(admin);

        // Back and forth, the older original follows.
        var originals = await OriginalsAsync(admin);
        Assert.Equal(["v1.1-to-v1.2.zip", "v1.1-to-v1.2.zip"], originals.Select(o => o.ReplacedBy));
        (await RestoreAsync(admin, originals.Single(o => o.Name == "v1.1-to-v1.2.7z"))).EnsureSuccessStatusCode();
        var older = Assert.Single(await OriginalsAsync(admin));
        Assert.Equal("v1.1-to-v1.2.7z", older.ReplacedBy);
        (await RestoreAsync(admin, older)).EnsureSuccessStatusCode();

        Assert.False(Path.Exists(GamePath(server, "v1.1-to-v1.2.7z")));
        AssertSame(after, Install(server, "v1.2.7z"));
    }

    [Fact]
    public async Task A_folder_is_not_made_if_that_would_sort_the_versions_differently()
    {
        await using var server = new TestServer();
        // Told apart by date only, and the files inside are newer than their archive.
        Put(server, "v1.0", "zip", Old(), day: 5);
        File.SetLastWriteTimeUtc(GamePath(server, "v1.0.zip"), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Put(server, "b500", "zip", New(), day: 3);
        var admin = await ScanAsync(server);
        var findings = (await CheckedAsync(admin, "folder")).Findings;

        await ConvertAsync(admin, findings.Single(f => f.Current == "v1.0.zip"));
        var report = await FinishedAsync(admin);

        Assert.Contains("anders sortieren", Assert.Single(report.Jobs).Message);
        Assert.True(File.Exists(GamePath(server, "v1.0.zip")));
        Assert.False(Directory.Exists(GamePath(server, "v1.0")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task A_folder_that_an_update_would_empty_is_not_lost()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "7z", Old());
        var after = New();
        var source = Directory.CreateTempSubdirectory("archieve-source-");
        WriteFiles(source.FullName, after, 2);
        Directory.CreateDirectory(Path.Join(source.FullName, "alt"));
        Run(source.FullName, "a", GamePath(server, "v1.2.7z"), ".");
        source.Delete(recursive: true);
        var admin = await ScanAsync(server);

        var report = await CheckedAsync(admin, "any", incremental: true);

        Assert.DoesNotContain(report.Findings, f => f.Kind == "update");
        Assert.Contains(report.Findings, f => f is { Reason: "notPossible", Current: "v1.2.7z" });
    }

    [Theory]
    [InlineData("zip", "7z")]
    [InlineData("folder", "7z")]
    [InlineData("zip", "folder")]
    public async Task A_cancelled_change_of_format_leaves_everything_as_it_was(string source, string target)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Needs a shell script as 7-Zip.");
        var tools = Directory.CreateTempSubdirectory("archieve-tools-");
        var script = Path.Join(tools.FullName, "7zz");
        // Packing and unpacking to disk never end on their own.
        await File.WriteAllTextAsync(script,
            "#!/bin/sh\nif [ \"$1\" = a ]; then sleep 600; fi\ncase \"$2\" in -o*) sleep 600;; esac\nexec 7z \"$@\"\n", Ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await using var server = new TestServer(sevenZip: script);
        var name = Put(server, "v1.2", source, New());
        var admin = await ScanAsync(server);
        var original = StorageOriginals.StampsOf(GamePath(server, name));
        await ConvertAsync(admin, Assert.Single((await CheckedAsync(admin, target)).Findings, f => f.Kind == "format"));
        var running = await WaitAsync(admin, r => r.Jobs is [{ Step: "pack" or "extract" }]);

        (await admin.PostAsync($"{Url}/jobs/{running.Jobs[0].Id}/cancel", null, Ct)).EnsureSuccessStatusCode();
        var report = await FinishedAsync(admin);

        Assert.Equal("cancelled", Assert.Single(report.Jobs).State);
        Assert.Equal(original, StorageOriginals.StampsOf(GamePath(server, name)));
        Assert.Equal([GamePath(server, name)],
            Directory.GetFileSystemEntries(GamePath(server)).Where(e => Path.GetFileName(e) != "game.nfo"));
        tools.Delete(recursive: true);
    }
}
