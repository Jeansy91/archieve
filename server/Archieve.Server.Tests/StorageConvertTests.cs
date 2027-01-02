using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Api;
using Archieve.Server.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Archieve.Server.Tests;

// Turning complete versions into updates. Needs 7-Zip in the PATH.
public partial class StorageConvertTests
{
    private const string Url = "/api/manage/storage";
    private const string Game = "Nordlicht";
    private const string DeletionList = ".archieve-deleted.txt";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A real program, so that 7-Zip uses its filter for machine code.
    private static readonly byte[] Program_ = File.ReadAllBytes(OperatingSystem.IsWindows()
        ? Environment.ProcessPath! : "/bin/ls");

    private static readonly byte[] Big = RandomNumberGenerator.GetBytes(300_000);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static Dictionary<string, byte[]> Old() => new()
    {
        ["spiel.exe"] = Program_,
        ["daten/gross.bin"] = Big,
        ["daten/-Übersicht der Höfe.txt"] = Text("alt"),
        ["-strich @zeichen.bin"] = RandomNumberGenerator.GetBytes(500),
        ["weg.txt"] = Text("weg"),
        ["alt/auch weg.txt"] = Text("weg"),
        ["start.sh"] = Text("#!/bin/sh\n"),
        ["leer.txt"] = [],
    };

    private static Dictionary<string, byte[]> New()
    {
        var files = Old();
        files.Remove("weg.txt");
        files.Remove("alt/auch weg.txt");
        files["daten/-Übersicht der Höfe.txt"] = Text("neu");
        files["-neu mit Leerzeichen und ü.bin"] = RandomNumberGenerator.GetBytes(700);
        files[" vorne.txt"] = Text("vorne");
        files["start.sh"] = Text("#!/bin/sh\necho neu\n");
        files["neu leer.txt"] = [];
        return files;
    }

    private static string GamePath(TestServer server, string path = "") => Path.Join(server.Games, Game, path);

    private static void Run(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("7z") { WorkingDirectory = folder, RedirectStandardOutput = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static void WriteFiles(string folder, Dictionary<string, byte[]> files, int day)
    {
        foreach (var (name, content) in files)
        {
            var file = Path.Join(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc));
            if (name.EndsWith(".sh", StringComparison.Ordinal) && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute);
        }
    }

    /// <param name="format">"7z", "zip" or "folder".</param>
    private static string Put(TestServer server, string version, string format, Dictionary<string, byte[]> files, int day = 1)
    {
        var name = format == "folder" ? version : $"{version}.{format}";
        var target = GamePath(server, name);
        if (format == "folder")
        {
            WriteFiles(target, files, day);
            return name;
        }
        var source = Directory.CreateTempSubdirectory("archieve-source-");
        WriteFiles(source.FullName, files, day);
        Directory.CreateDirectory(GamePath(server));
        Run(source.FullName, "a", format == "7z" ? "-t7z" : "-tzip", "-mx=9", target, ".");
        File.SetLastWriteTimeUtc(target, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc));
        source.Delete(recursive: true);
        return name;
    }

    /// <summary>What installing these packages one after the other gives.</summary>
    private static Dictionary<string, byte[]> Install(TestServer server, params string[] packages)
    {
        var installed = new Dictionary<string, byte[]>();
        foreach (var name in packages)
        {
            var package = GamePath(server, name);
            DirectoryInfo? unpacked = null;
            if (File.Exists(package))
            {
                unpacked = Directory.CreateTempSubdirectory("archieve-unpacked-");
                Run(unpacked.FullName, "x", "-y", package);
                package = unpacked.FullName;
            }
            var files = Read(package);
            if (name.Contains("-to-") && files.Remove(DeletionList, out var list))
                foreach (var line in Encoding.UTF8.GetString(list).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    Assert.True(installed.Remove(line), line);
            foreach (var (path, content) in files)
                installed[path] = content;
            unpacked?.Delete(recursive: true);
        }
        return installed;
    }

    private static Dictionary<string, byte[]> Read(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .ToDictionary(f => Path.GetRelativePath(folder, f.FullName).Replace('\\', '/'), f => File.ReadAllBytes(f.FullName));

    private static void AssertSame(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, content) in expected)
            Assert.True(content.AsSpan().SequenceEqual(actual[path]), path);
    }

    private static async Task<HttpClient> ScanAsync(TestServer server)
    {
        var admin = await server.CreateAdminAsync();
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
        return admin;
    }

    private static async Task<StorageReport> GetAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<StorageReport>(Url, Ct))!;

    private static async Task<StorageReport> WaitAsync(HttpClient admin, Func<StorageReport, bool> until)
    {
        while (true)
        {
            var report = await GetAsync(admin);
            if (until(report))
                return report;
            await Task.Delay(20, Ct);
        }
    }

    private static Task<StorageReport> FinishedAsync(HttpClient admin) =>
        WaitAsync(admin, r => r.Jobs.All(j => j.IsFinished) && !r.IsChecking);

    private static async Task<List<StorageFinding>> ProposeAsync(HttpClient admin, string format = "any", int minSaving = 10)
    {
        (await admin.PutAsJsonAsync($"{Url}/rules", new StorageRules(format, true, minSaving, null), Ct)).EnsureSuccessStatusCode();
        var report = await WaitAsync(admin, r => !r.IsChecking && r.CheckedAt is not null);
        return [.. report.Findings.Where(f => f.Kind == "update")];
    }

    private static async Task<StorageReport> ConvertAsync(HttpClient admin, params StorageFinding[] findings)
    {
        var response = await admin.PostAsJsonAsync($"{Url}/convert",
            new ConvertRequest([.. findings.Select(f => new ConvertItem(f.GameId, f.Current, f.Target))]), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StorageReport>(Ct))!;
    }

    private static async Task<List<OriginalInfo>> OriginalsAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<List<OriginalInfo>>($"{Url}/originals", Ct))!;

    private static Task<HttpResponseMessage> RestoreAsync(HttpClient admin, OriginalInfo original) =>
        admin.PostAsJsonAsync($"{Url}/originals/restore", new OriginalItem(original.GameId, original.Name), Ct);

    private static async Task<OriginalsDeleted> DeleteAsync(HttpClient admin, params OriginalItem[] items)
    {
        var response = await admin.PostAsJsonAsync($"{Url}/originals/delete", new OriginalsRequest([.. items]), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OriginalsDeleted>(Ct))!;
    }

    // A download, after which the original counts as in use for a minute.
    private static async Task DownloadAsync(HttpClient admin, Guid game, string package)
    {
        var path = Directory.Exists(package) ? "spiel.exe" : package;
        var response = await admin.GetAsync(
            $"/api/games/{game}/file?package={Uri.EscapeDataString(package)}&path={Uri.EscapeDataString(path)}", Ct);
        response.EnsureSuccessStatusCode();
        await response.Content.ReadAsByteArrayAsync(Ct);
    }

    /// <summary>Two versions and a job that waits because the newer one was just downloaded.</summary>
    private static async Task<(HttpClient Admin, StorageFinding Finding)> WaitingForDownloadAsync(TestServer server)
    {
        Put(server, "v1.1", "7z", Old());
        Put(server, "v1.2", "7z", New(), day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single(await ProposeAsync(admin));
        await DownloadAsync(admin, finding.GameId, "v1.2.7z");
        await ConvertAsync(admin, finding);
        await WaitAsync(admin, r => r.Jobs is [{ Step: "downloads" }]);
        return (admin, finding);
    }

    [Theory]
    [InlineData("7z", "any", "7z")]
    [InlineData("zip", "any", "zip")]
    [InlineData("folder", "any", "folder")]
    [InlineData("7z", "zip", "zip")]
    [InlineData("zip", "folder", "folder")]
    [InlineData("folder", "7z", "7z")]
    public async Task A_complete_version_becomes_an_update_and_can_be_restored(string source, string rule, string result)
    {
        await using var server = new TestServer();
        var (before, after) = (Old(), New());
        var first = Put(server, "v1.1", source, before);
        // Files in folders are told apart by size and time, so what stays the same keeps its time.
        var day = source == "folder" ? 1 : 2;
        var second = Put(server, "v1.2", source, after, day);
        var admin = await ScanAsync(server);
        var original = StorageOriginals.StampsOf(GamePath(server, second));
        var size = (await TestServer.AllGamesAsync(admin)).Games.Single().Size;
        var finding = Assert.Single(await ProposeAsync(admin, rule));
        var target = result == "folder" ? "v1.1-to-v1.2" : $"v1.1-to-v1.2.{result}";
        Assert.Equal(target, finding.Target);
        if (source == "7z")
            AssertFiltered(GamePath(server, second));

        await ConvertAsync(admin, finding);
        var report = await FinishedAsync(admin);

        var job = Assert.Single(report.Jobs);
        Assert.Equal((null, "done"), (job.Message, job.State));
        Assert.Equal(StorageOriginals.StampsOf(GamePath(server, target)).Sum(s => s.Size), job.NewSize);
        Assert.Equal(new OriginalsSummary(1, original.Sum(s => s.Size)), report.Originals);
        Assert.DoesNotContain(report.Findings, f => f.Kind == "update");
        Assert.False(Path.Exists(GamePath(server, second)));
        Assert.Equal(original, StorageOriginals.StampsOf(GamePath(server, $".archieve/originals/{second}")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve/work")));
        AssertSame(after, Install(server, first, target));
        var content = (await admin.GetFromJsonAsync<GameContent>($"/api/games/{job.GameId}/versions", Ct))!;
        Assert.Equal([first, target], content.Versions.Single(v => v.Version == "v1.2").Packages);
        if (result == "folder" && !OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(GamePath(server, $"{target}/start.sh")).HasFlag(UnixFileMode.UserExecute));
            Assert.Equal(new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(GamePath(server, $"{target}/start.sh")));
        }

        // What Archieve keeps for itself is no part of the game.
        (await admin.PostAsync("/api/library/scan", null, Ct)).EnsureSuccessStatusCode();
        await TestServer.WaitForBackgroundAsync(admin);
        var now = (await TestServer.AllGamesAsync(admin)).Games.Single().Size;
        Assert.True(now < size, $"{now} {size}");
        var download = $"/api/games/{job.GameId}/file?package=&path={Uri.EscapeDataString($".archieve/originals/{second}.archieve.json")}";
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(download, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/games/{job.GameId}/files?package=.archieve", Ct)).StatusCode);

        var listed = Assert.Single(await OriginalsAsync(admin));
        Assert.Equal((second, target, true), (listed.Name, listed.ReplacedBy, listed.CanRestore));
        var restored = await RestoreAsync(admin, listed);

        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Empty((await restored.Content.ReadFromJsonAsync<List<OriginalInfo>>(Ct))!);
        Assert.Equal(original, StorageOriginals.StampsOf(GamePath(server, second)));
        Assert.False(Path.Exists(GamePath(server, target)));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
        AssertSame(after, Install(server, second));
    }

    private static void AssertFiltered(string archive)
    {
        var start = new ProcessStartInfo("7z") { RedirectStandardOutput = true };
        foreach (var argument in new[] { "l", "-slt", archive })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Assert.Contains("BCJ", process.StandardOutput.ReadToEnd());
        process.WaitForExit();
    }

    [Fact]
    public async Task A_second_update_builds_on_the_first_and_the_oldest_runs_first()
    {
        await using var server = new TestServer();
        var third = New();
        third["daten/-Übersicht der Höfe.txt"] = Text("drei");
        third.Remove("-strich @zeichen.bin");
        third["weg.txt"] = Text("wieder da");
        Put(server, "v1.1", "7z", Old());
        Put(server, "v1.2", "7z", New(), day: 2);
        Put(server, "v1.3", "7z", third, day: 3);
        var admin = await ScanAsync(server);
        var findings = await ProposeAsync(admin);
        Assert.Equal(["v1.2.7z", "v1.3.7z"], findings.Select(f => f.Current));

        var queued = await ConvertAsync(admin, findings[1], findings[0]);
        await ConvertAsync(admin, findings[0]);
        var report = await FinishedAsync(admin);

        Assert.Equal(["v1.2.7z", "v1.3.7z"], queued.Jobs.Select(j => j.Current));
        Assert.Equal([(null, "done"), (null, "done")], report.Jobs.Select(j => (j.Message, j.State)));
        AssertSame(third, Install(server, "v1.1.7z", "v1.1-to-v1.2.7z", "v1.2-to-v1.3.7z"));
        Assert.Equal(["v1.2.7z", "v1.3.7z"], (await OriginalsAsync(admin)).Select(o => o.Name));

        var cleared = await (await admin.PostAsync($"{Url}/jobs/clear", null, Ct)).Content.ReadFromJsonAsync<StorageReport>(Ct);
        Assert.Empty(cleared!.Jobs);
    }

    [Fact]
    public async Task Originals_are_only_deleted_by_their_listed_name()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "zip", Old());
        Put(server, "v1.2", "zip", New(), day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single(await ProposeAsync(admin));
        await ConvertAsync(admin, finding);
        await FinishedAsync(admin);
        var foreign = GamePath(server, ".archieve/originals/fremd.txt");
        await File.WriteAllTextAsync(foreign, "x", Ct);

        var result = await DeleteAsync(admin,
            new OriginalItem(finding.GameId, "../../v1.1.zip"), new OriginalItem(finding.GameId, "fremd.txt"),
            new OriginalItem(Guid.NewGuid(), "v1.2.zip"));

        Assert.Equal(3, result.Failed.Count);
        Assert.Single(result.Originals);
        Assert.True(File.Exists(GamePath(server, "v1.1.zip")));

        result = await DeleteAsync(admin, new OriginalItem(finding.GameId, "v1.2.zip"));

        Assert.Empty(result.Failed);
        Assert.Empty(result.Originals);
        Assert.Equal([foreign], Directory.GetFiles(GamePath(server, ".archieve"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_restore_overwrites_nothing_and_keeps_a_changed_update()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "zip", Old());
        Put(server, "v1.2", "zip", New(), day: 2);
        var admin = await ScanAsync(server);
        await ConvertAsync(admin, Assert.Single(await ProposeAsync(admin)));
        await FinishedAsync(admin);

        await File.WriteAllTextAsync(GamePath(server, "v1.2.zip"), "neu", Ct);
        var original = Assert.Single(await OriginalsAsync(admin));
        Assert.False(original.CanRestore);
        Assert.Equal(HttpStatusCode.Conflict, (await RestoreAsync(admin, original)).StatusCode);
        Assert.Equal("neu", await File.ReadAllTextAsync(GamePath(server, "v1.2.zip"), Ct));

        File.Delete(GamePath(server, "v1.2.zip"));
        File.SetLastWriteTimeUtc(GamePath(server, "v1.1-to-v1.2.zip"), DateTime.UtcNow);
        var refused = await RestoreAsync(admin, original);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("geändert", await refused.Content.ReadAsStringAsync(Ct));
        Assert.True(File.Exists(GamePath(server, "v1.1-to-v1.2.zip")));

        Assert.Equal(HttpStatusCode.NotFound, (await RestoreAsync(admin, original with { Name = "v9.zip" })).StatusCode);
    }

    [Fact]
    public async Task An_update_that_saves_too_little_is_discarded()
    {
        await using var server = new TestServer();
        // The estimate goes by the ratio of the whole archive, which the empty file makes look far better.
        var zeros = new byte[20_000_000];
        Put(server, "v1.1", "7z", new() { ["leer.bin"] = zeros, ["zufall.bin"] = RandomNumberGenerator.GetBytes(200_000) });
        Put(server, "v1.2", "7z", new() { ["leer.bin"] = zeros, ["zufall.bin"] = RandomNumberGenerator.GetBytes(200_000) }, day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single(await ProposeAsync(admin));

        await ConvertAsync(admin, finding);
        var report = await FinishedAsync(admin);

        var job = Assert.Single(report.Jobs);
        Assert.Equal("failed", job.State);
        Assert.Contains("kleiner", job.Message);
        Assert.True(File.Exists(GamePath(server, "v1.2.7z")));
        Assert.False(File.Exists(GamePath(server, "v1.1-to-v1.2.7z")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task A_proposal_that_no_longer_holds_fails()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "zip", Old());
        Put(server, "v1.2", "zip", New(), day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single(await ProposeAsync(admin));

        await ConvertAsync(admin, finding with { Target = "v1.0-to-v1.2.zip" });
        var report = await FinishedAsync(admin);

        Assert.Contains("geändert", Assert.Single(report.Jobs).Message);
        Assert.True(File.Exists(GamePath(server, "v1.2.zip")));
    }

    [Fact]
    public async Task A_download_of_the_original_is_waited_for()
    {
        await using var server = new TestServer();
        var (admin, _) = await WaitingForDownloadAsync(server);
        Assert.True(File.Exists(GamePath(server, "v1.2.7z")));
        Assert.False(File.Exists(GamePath(server, "v1.1-to-v1.2.7z")));

        server.Clock.Advance(TimeSpan.FromSeconds(61));
        var report = await FinishedAsync(admin);

        Assert.Equal("done", Assert.Single(report.Jobs).State);
        Assert.True(File.Exists(GamePath(server, "v1.1-to-v1.2.7z")));
    }

    [Theory]
    [InlineData("v1.1-to-v1.2.7z", "schon")]
    [InlineData("v1.1.7z", "geändert")]
    public async Task What_changes_in_the_meantime_stops_the_swap(string file, string message)
    {
        await using var server = new TestServer();
        var (admin, _) = await WaitingForDownloadAsync(server);

        await File.WriteAllTextAsync(GamePath(server, file), "dazwischen", Ct);
        server.Clock.Advance(TimeSpan.FromSeconds(61));
        var report = await FinishedAsync(admin);

        Assert.Contains(message, Assert.Single(report.Jobs).Message);
        Assert.Equal("dazwischen", await File.ReadAllTextAsync(GamePath(server, file), Ct));
        Assert.True(File.Exists(GamePath(server, "v1.2.7z")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task A_running_job_keeps_names_and_can_be_cancelled()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Needs a shell script as 7-Zip.");
        var tools = Directory.CreateTempSubdirectory("archieve-tools-");
        var script = Path.Join(tools.FullName, "7zz");
        // Packing never ends on its own.
        await File.WriteAllTextAsync(script, "#!/bin/sh\nif [ \"$1\" = a ]; then sleep 600; fi\nexec 7z \"$@\"\n", Ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await using var server = new TestServer(sevenZip: script);
        Put(server, "v1.1", "7z", Old());
        Put(server, "v1.2", "7z", New(), day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single(await ProposeAsync(admin));
        await ConvertAsync(admin, finding);
        var running = await WaitAsync(admin, r => r.Jobs is [{ Step: "pack" }]);
        // A finding stays while its job runs.
        Assert.Single(running.Findings, f => f.Kind == "update");
        var waiting = await ConvertAsync(admin, finding with { Current = "v9.7z" });

        var renamed = await (await admin.PostAsJsonAsync($"{Url}/rename",
            new RenameRequest([new RenameItem(finding.GameId, "folder", [new RenameName(Game, "Anders")])]), Ct))
            .Content.ReadFromJsonAsync<RenameResult>(Ct);
        Assert.Contains("wandelt", Assert.Single(renamed!.Failed).Message);

        foreach (var job in Enumerable.Reverse(waiting.Jobs))
            (await admin.PostAsync($"{Url}/jobs/{job.Id}/cancel", null, Ct)).EnsureSuccessStatusCode();
        var report = await FinishedAsync(admin);

        Assert.Equal(["cancelled", "cancelled"], report.Jobs.Select(j => j.State));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
        Assert.True(File.Exists(GamePath(server, "v1.2.7z")));
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.PostAsync($"{Url}/jobs/{Guid.NewGuid()}/cancel", null, Ct)).StatusCode);
        tools.Delete(recursive: true);
    }

    [Fact]
    public async Task Queued_jobs_start_again_after_a_restart()
    {
        await using var server = new TestServer();
        await WaitingForDownloadAsync(server);
        await server.Services.GetRequiredService<StorageConverter>().StopAsync(Ct);
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
        var id = Assert.Single(server.Services.GetRequiredService<StorageJobs>().Snapshot()).Id;
        Assert.Contains(id.ToString(), await File.ReadAllTextAsync(Path.Join(server.Data, "storage-jobs.json"), Ct));
        // As after a crash.
        var leftover = GamePath(server, ".archieve/work/rest/files");
        Directory.CreateDirectory(leftover);

        // A second server on the same folders. It knows of no download.
        await using var restarted = server.WithWebHostBuilder(_ => { });
        var jobs = restarted.Services.GetRequiredService<StorageJobs>();
        while (!jobs.Snapshot().All(j => j.IsFinished))
            await Task.Delay(20, Ct);

        Assert.Equal((id, "done"), (Assert.Single(jobs.Snapshot()).Id, jobs.Snapshot()[0].State));
        Assert.False(Directory.Exists(leftover));
        Assert.True(File.Exists(GamePath(server, "v1.1-to-v1.2.7z")));
    }

    [Fact]
    public async Task A_download_that_never_ends_is_given_up_after_hours()
    {
        await using var server = new TestServer();
        var (admin, finding) = await WaitingForDownloadAsync(server);
        using var download = server.Services.GetRequiredService<DownloadTracker>().Begin(finding.GameId, "v1.2.7z");

        StorageReport report;
        do
        {
            server.Clock.Advance(TimeSpan.FromHours(6));
            await Task.Delay(20, Ct);
            report = await GetAsync(admin);
        } while (!report.Jobs.All(j => j.IsFinished));

        Assert.Contains("heruntergeladen", Assert.Single(report.Jobs).Message);
        Assert.True(File.Exists(GamePath(server, "v1.2.7z")));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task A_job_that_was_cut_off_twice_fails()
    {
        var data = Directory.CreateTempSubdirectory("archieve-jobs-");
        var file = Path.Join(data.FullName, "storage-jobs.json");
        // As an older server left it, without a count.
        await File.WriteAllTextAsync(file, $$"""
            [{"id":"{{Guid.NewGuid()}}","gameId":"{{Guid.NewGuid()}}","title":"Nordlicht","kind":"convert",
            "current":"v2.7z","target":"v1-to-v2.7z","state":"waiting","size":1}]
            """, Ct);
        StorageJobs Start() => new(file, NullLogger<StorageJobs>.Instance);

        // A normal stop does not count.
        var jobs = Start();
        using var cancel = new CancellationTokenSource();
        var job = await jobs.TakeAsync(cancel, Ct);
        jobs.Requeue(job.Id);
        jobs = Start();
        Assert.Equal(("waiting", 0), (jobs.Snapshot()[0].State, jobs.Snapshot()[0].Interrupted));

        await jobs.TakeAsync(cancel, Ct);
        jobs = Start();
        Assert.Equal(("waiting", 1), (jobs.Snapshot()[0].State, jobs.Snapshot()[0].Interrupted));
        // Another restart before it runs again adds nothing.
        jobs = Start();
        Assert.Equal(1, jobs.Snapshot()[0].Interrupted);

        await jobs.TakeAsync(cancel, Ct);
        jobs = Start();
        Assert.Equal("failed", jobs.Snapshot()[0].State);
        Assert.Contains("zweimal", jobs.Snapshot()[0].Message);
        Assert.Empty(Start().Snapshot());
        data.Delete(recursive: true);
    }

    [Theory]
    [InlineData(".archieve")]
    [InlineData(".archieve/originals")]
    public async Task Originals_behind_a_link_are_left_alone(string link)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Needs a symbolic link.");
        await using var server = new TestServer();
        Put(server, "v1.1", "zip", Old());
        Put(server, "v1.2", "zip", New(), day: 2);
        var admin = await ScanAsync(server);
        var finding = Assert.Single(await ProposeAsync(admin));
        await ConvertAsync(admin, finding);
        await FinishedAsync(admin);
        var listed = Assert.Single(await OriginalsAsync(admin));
        var elsewhere = Path.Join(Directory.CreateTempSubdirectory("archieve-elsewhere-").FullName, "moved");
        Directory.Move(GamePath(server, link), elsewhere);
        Directory.CreateSymbolicLink(GamePath(server, link), elsewhere);

        Assert.Empty(await OriginalsAsync(admin));
        Assert.Equal(HttpStatusCode.NotFound, (await RestoreAsync(admin, listed)).StatusCode);
        var deleted = await DeleteAsync(admin, new OriginalItem(listed.GameId, listed.Name));

        Assert.Single(deleted.Failed);
        Assert.Single(Directory.GetFiles(elsewhere, "v1.2.zip", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_restore_removes_only_a_package_of_the_game()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "zip", Old());
        Put(server, "v1.2", "zip", New(), day: 2);
        var admin = await ScanAsync(server);
        await ConvertAsync(admin, Assert.Single(await ProposeAsync(admin)));
        await FinishedAsync(admin);
        var foreign = GamePath(server, "notizen.txt");
        await File.WriteAllTextAsync(foreign, "meins", Ct);
        StorageOriginals.Write(GamePath(server), "v1.2.zip", new OriginalManifest(
            DateTime.UtcNow, 1, "notizen.txt", StorageOriginals.StampsOf(foreign)));

        var refused = await RestoreAsync(admin, Assert.Single(await OriginalsAsync(admin)));

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("kein Paket", await refused.Content.ReadAsStringAsync(Ct));
        Assert.True(File.Exists(foreign));
        Assert.False(File.Exists(GamePath(server, "v1.2.zip")));
    }

    [Theory]
    [InlineData("7z", DeletionList)]
    [InlineData("zip", ".Archieve-Deleted.TXT")]
    [InlineData("folder", ".ARCHIEVE-DELETED.TXT")]
    public async Task A_version_with_its_own_list_of_deleted_files_is_not_converted(string format, string name)
    {
        await using var server = new TestServer();
        var after = New();
        after[name] = Text("meins");
        Put(server, "v1.1", format, Old());
        // Files in folders are told apart by size and time, so what stays the same keeps its time.
        var second = Put(server, "v1.2", format, after, day: format == "folder" ? 1 : 2);
        var admin = await ScanAsync(server);

        await ConvertAsync(admin, Assert.Single(await ProposeAsync(admin)));
        var report = await FinishedAsync(admin);

        var job = Assert.Single(report.Jobs);
        Assert.Equal("failed", job.State);
        Assert.Contains("enthält selbst", job.Message);
        Assert.True(Path.Exists(GamePath(server, second)));
        Assert.False(Directory.Exists(GamePath(server, ".archieve")));
    }

    [Fact]
    public async Task An_unknown_packing_method_is_refused()
    {
        await using var server = new TestServer();
        Put(server, "v1.1", "zip", Old());
        var source = Directory.CreateTempSubdirectory("archieve-source-");
        WriteFiles(source.FullName, New(), 2);
        Run(source.FullName, "a", "-tzip", "-mm=xz", GamePath(server, "v1.2.zip"), ".");
        source.Delete(recursive: true);
        var admin = await ScanAsync(server);

        await ConvertAsync(admin, Assert.Single(await ProposeAsync(admin)));
        var report = await FinishedAsync(admin);

        Assert.Contains("„xz“", Assert.Single(report.Jobs).Message);
        Assert.True(File.Exists(GamePath(server, "v1.2.zip")));
    }

    [Theory]
    [InlineData("a.7z", "-m0=PPMd:mem=3000k", 3000L << 10)]
    [InlineData("a.7z", "-m0=PPMd", 1L << 24)]
    [InlineData("a.zip", "-mm=PPMd", 256L << 20)]
    [InlineData("a.zip", "-mm=Deflate", 0L)]
    public async Task The_memory_of_ppmd_counts(string name, string method, long memory)
    {
        var folder = Directory.CreateTempSubdirectory("archieve-list-");
        // Large enough that 7-Zip does not cut the memory down.
        await File.WriteAllBytesAsync(Path.Join(folder.FullName, "gross.bin"), new byte[20_000_000], Ct);
        Run(folder.FullName, "a", method, name, "gross.bin");

        var list = await new SevenZip(null).ListAsync(Path.Join(folder.FullName, name), Ct);

        Assert.Equal((memory, null), (list.Dictionary, list.UnknownMethod));
        folder.Delete(recursive: true);
    }

    [Fact]
    public async Task A_listing_that_is_too_large_is_refused()
    {
        var folder = Directory.CreateTempSubdirectory("archieve-list-");
        WriteFiles(folder.FullName, Old(), 1);
        Run(folder.FullName, "a", "a.7z", ".");
        var archive = Path.Join(folder.FullName, "a.7z");

        await Assert.ThrowsAsync<ArchiveTooLargeException>(() => new SevenZip(null, maxEntries: 3).ListAsync(archive, Ct));
        await Assert.ThrowsAsync<ArchiveTooLargeException>(() => new SevenZip(null, maxListing: 100).ListAsync(archive, Ct));
        folder.Delete(recursive: true);
    }

    [Fact]
    public async Task Only_admins_may_convert()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var (member, _) = await server.CreateMemberAsync(admin, "Mia");

        foreach (var (client, status) in new[] { (member, HttpStatusCode.Forbidden), (server.CreateClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(status, (await client.PutAsJsonAsync($"{Url}/packing", PackSettings.Defaults, Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsJsonAsync($"{Url}/convert", new ConvertRequest([]), Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsync($"{Url}/jobs/{Guid.NewGuid()}/cancel", null, Ct)).StatusCode);
            Assert.Equal(status, (await client.PostAsync($"{Url}/jobs/clear", null, Ct)).StatusCode);
            Assert.Equal(status, (await client.GetAsync($"{Url}/originals", Ct)).StatusCode);
            Assert.Equal(status,
                (await client.PostAsJsonAsync($"{Url}/originals/restore", new OriginalItem(Guid.NewGuid(), "v1"), Ct)).StatusCode);
            Assert.Equal(status,
                (await client.PostAsJsonAsync($"{Url}/originals/delete", new OriginalsRequest([]), Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task Without_seven_zip_nothing_is_queued()
    {
        await using var server = new TestServer(sevenZip: "/gibt/es/nicht");
        var admin = await server.CreateAdminAsync();

        Assert.False((await GetAsync(admin)).CanPack);
        var response = await admin.PostAsJsonAsync(
            $"{Url}/convert", new ConvertRequest([new ConvertItem(Guid.NewGuid(), "v2.7z", "v1-to-v2.7z")]), Ct);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync($"{Url}/convert", new ConvertRequest([]), Ct)).StatusCode);
    }

    [Fact]
    public async Task How_to_pack_is_checked_and_saved_next_to_the_rules()
    {
        await using var server = new TestServer();
        var admin = await server.CreateAdminAsync();
        var report = await GetAsync(admin);
        Assert.Equal(new PackSettings(5, 32, 32, true, 2), report.Packing);
        Assert.True(report.CanPack);
        Assert.True(report.Memory > 0);

        var defaults = PackSettings.Defaults;
        foreach (var invalid in new[]
        {
            defaults with { Level = 2 }, defaults with { DictionaryMb = 3 }, defaults with { WordSize = 4 },
            defaults with { WordSize = 274 }, defaults with { Threads = 0 }, defaults with { Threads = 65 },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{Url}/packing", invalid, Ct)).StatusCode);

        var packing = new PackSettings(9, 3840, 273, false, 64);
        (await admin.PutAsJsonAsync($"{Url}/packing", packing, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"{Url}/rules", new StorageRules("7z", true, 50, null), Ct)).EnsureSuccessStatusCode();

        var file = Path.Join(server.Data, "storage.json");
        var read = new StorageSettings(file, NullLogger<StorageSettings>.Instance);
        Assert.Equal((packing, "7z"), (read.Packing, read.Current.Format));

        await File.WriteAllTextAsync(file, """{"format":"zip","incremental":true,"minSaving":30,"folderPattern":null}""", Ct);
        read = new StorageSettings(file, NullLogger<StorageSettings>.Instance);
        Assert.Equal((defaults, "zip"), (read.Packing, read.Current.Format));
    }

    [Fact]
    public void The_dictionary_is_never_larger_than_the_content()
    {
        var packing = PackSettings.Defaults with { DictionaryMb = 3840, Threads = 5 };

        Assert.Equal(1, packing.DictionaryFor(0));
        Assert.Equal(64, packing.DictionaryFor(33 * 1048576));
        Assert.Equal(3840, packing.DictionaryFor(100L << 30));
        Assert.Equal((300 + 2 * 1152) * 1048576L, packing.MemoryFor(64, 1L << 30));
        // Too little content for a second block.
        Assert.Equal((300 + 672) * 1048576L, packing.MemoryFor(64, 256L << 20));
        Assert.Equal(0xCBF43926, Crc32.Append(0, Text("123456789")));
    }
}
