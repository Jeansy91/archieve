using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Turns complete versions into updates and versions into another format, one at a time in the background.
/// Everything is made in ".archieve/work" in the game's folder and compared with the original by content. Only then
/// the new package takes its place, and the original is kept, see <see cref="StorageOriginals"/>.
/// </summary>
public class StorageConverter(
    StorageJobs jobs, StorageSettings settings, StorageCheck check, GamesFolder folder, SevenZip sevenZip,
    StorageOriginals originals, DownloadTracker downloads, GameMedia media, GamePackages packages, StartGuessSignal guesses,
    IServiceScopeFactory scopes, TimeProvider time, ILogger<StorageConverter> logger) : BackgroundService
{
    // Besides what the files themselves take.
    private const long DiskMargin = 256_000_000;

    // For downloads of the version to pause.
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(6);

    private const string Changed = "Der Ordner hat sich inzwischen geändert. Prüfe ihn noch einmal.";

    private sealed class Refused(string message) : Exception(message);

    /// <summary>A package that a conversion reads.</summary>
    /// <param name="List">Null for a folder.</param>
    private record Source(GamePackage Package, string Path, List<FileStamp> Stamps, ArchiveList? List)
    {
        public long ContentSize => List?.Entries.Sum(e => e.Size) ?? Stamps.Sum(f => f.Size);
    }

    /// <summary>Queues a conversion for each game that is there, the oldest version of a game first.</summary>
    public async Task EnqueueAsync(List<(Guid GameId, string Current, string Target)> wanted)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var ids = wanted.Select(w => w.GameId).Distinct().ToList();
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing && ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id);

        var versions = new Dictionary<Guid, (List<GamePackage> Packages, List<GameVersion> Versions)>();
        foreach (var game in games.Values)
        {
            try
            {
                var content = packages.Read(game.Folder, game.VersionOrder, game.HiddenVersions);
                versions[game.Id] = (content.Packages, content.Versions);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The job says that the folder cannot be read.
                versions[game.Id] = ([], []);
            }
        }

        jobs.Add(
            wanted.Where(w => games.ContainsKey(w.GameId)).Select(w => new StorageJob(
                Guid.NewGuid(), w.GameId, games[w.GameId].Title, KindOf(w.Current, w.Target), w.Current, w.Target,
                StorageJob.Waiting, null, null,
                versions[w.GameId].Packages.FirstOrDefault(p => p.Name == w.Current)?.Size ?? 0, null, null)),
            // Versions are listed newest first.
            job => versions.TryGetValue(job.GameId, out var known)
                ? known.Versions.FindIndex(v => v.Packages[^1] == job.Current)
                : 0);
    }

    // The same name in another format, or an update with its own name.
    private static string KindOf(string current, string target)
    {
        return LabelOf(current).Equals(LabelOf(target), StringComparison.OrdinalIgnoreCase) ? "format" : "convert";

        static string LabelOf(string name) => GamePackages.IsArchive(name) ? Path.GetFileNameWithoutExtension(name) : name;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first job must not hold up the start of the server.
        await Task.Yield();
        RemoveLeftovers();
        while (!stoppingToken.IsCancellationRequested)
        {
            using var cancel = new CancellationTokenSource();
            var job = await jobs.TakeAsync(cancel, stoppingToken);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, cancel.Token);
            try
            {
                var newSize = await ConvertAsync(job, both.Token);
                jobs.Finish(job.Id, StorageJob.Done, newSize: newSize);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                // It starts again with the server, and this stop does not count against it.
                jobs.Requeue(job.Id);
                return;
            }
            catch (Exception) when (cancel.IsCancellationRequested)
            {
                jobs.Finish(job.Id, StorageJob.Cancelled);
            }
            catch (Refused e)
            {
                jobs.Finish(job.Id, StorageJob.Failed, e.Message);
            }
            // Whatever it was, the next job has to run.
            catch (Exception e)
            {
                logger.LogError(e, "Converting {Version} of {Game} failed.", job.Current, job.Title);
                jobs.Finish(job.Id, StorageJob.Failed, e switch
                {
                    SevenZipException => "7-Zip ist mit einem Fehler beendet. Ist ein Archiv beschädigt oder die Festplatte voll? Mehr steht im Protokoll des Servers.",
                    IOException or UnauthorizedAccessException => "Archieve kann im Ordner des Spiels nicht lesen oder schreiben. Prüfe die Rechte (Benutzer 1654) und den freien Platz.",
                    InvalidDataException => "Ein Paket dieses Spiels ist beschädigt oder enthält ungültige Namen.",
                    _ => "Das Umwandeln hat nicht geklappt. Mehr steht im Protokoll des Servers.",
                });
            }
        }
    }

    // What a crash left behind. Originals are never touched.
    private void RemoveLeftovers()
    {
        foreach (var (_, title, path) in originals.Games())
        {
            try
            {
                var work = new DirectoryInfo(StorageOriginals.WorkOf(path));
                if (!work.Exists || work.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || work.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                work.Delete(recursive: true);
                StorageOriginals.Tidy(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "Leftovers in the folder of {Game} could not be removed.", title);
            }
        }
    }

    /// <summary>Runs one job from start to end.</summary>
    /// <returns>The size of the new package.</returns>
    private async Task<long> ConvertAsync(StorageJob job, CancellationToken ct)
    {
        jobs.Progress(job.Id, "compare", null);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var game = await db.Games.SingleOrDefaultAsync(g => g.Id == job.GameId && !g.IsMissing, ct)
            ?? throw new Refused("Dieses Spiel gibt es nicht mehr.");
        var rules = settings.Current;
        var path = folder.PathOf(game.Folder);
        var conversion = check.Propose(game, rules, job.Current, job.Target, ct) ?? throw new Refused(Changed);
        var (previous, complete) = (conversion.Previous, conversion.Complete);
        var isFormat = conversion.Finding.Kind == "format";

        var sources = new List<Source>();
        foreach (var package in previous.Append(complete))
            sources.Add(await OpenAsync(package, Path.Join(path, package.Name), ct));
        // An update keeps its list, a complete version must not have one of its own.
        if (complete.From is null)
            CheckNoDeletionList(complete.Name, sources[^1].List?.Entries.Select(e => e.Name)
                ?? Directory.EnumerateFiles(sources[^1].Path).Select(f => Path.GetFileName(f)));

        var work = Path.Join(StorageOriginals.WorkOf(path), job.Id.ToString("N"));
        try
        {
            var package = Path.Join(work, "package", job.Target);
            if (isFormat)
                await RepackAsync(job, sources[^1], path, work, package, ct);
            else
                await MakeUpdateAsync(job, sources, path, work, package, ct);

            var newSize = StorageOriginals.StampsOf(package).Sum(s => s.Size);
            var saving = complete.Size > 0 ? Math.Floor((complete.Size - newSize) * 100.0 / complete.Size) : 0;
            if (!isFormat && saving < rules.MinSaving)
                throw new Refused(
                    $"Das Update ist mit {Size(newSize)} nicht um mindestens {rules.MinSaving} % kleiner als die vollständige Version mit {Size(complete.Size)}. Es wurde verworfen.");

            var stamps = StorageOriginals.StampsOf(package);
            await SwapAsync(job, db, game, path, package, sources.ConvertAll(s => (s.Path, s.Stamps)), complete, isFormat, ct);
            // An earlier original may name what has just got another name.
            if (isFormat)
                originals.Repoint(path, complete.Name, sources[^1].Stamps, job.Target, stamps);
            check.Resolve([(job.GameId, conversion.Finding.Kind, job.Current)]);
            guesses.Wake();
            return newSize;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                    Directory.Delete(work, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{Folder} could not be removed.", work);
            }
            StorageOriginals.Tidy(path);
        }
    }

    // Lists an archive and refuses what cannot be converted safely.
    private async Task<Source> OpenAsync(GamePackage package, string path, CancellationToken ct)
    {
        var stamps = StorageOriginals.StampsOf(path);
        if (!package.IsArchive)
            return new Source(package, path, stamps, null);
        var list = await ListAsync(path, package.Name, ct);
        if (list.UnknownMethod is { } method)
            throw new Refused($"„{package.Name}“ ist mit „{method}“ gepackt, das kennt Archieve nicht. Packe die Version neu und versuche es noch einmal.");
        // Old ZIPs do not say how names are encoded. If two programs read them differently, so may the client.
        if (!list.Entries.Where(e => !e.IsFolder && !e.Name.Equals(PackageListing.DeletionList, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Name).ToHashSet().SetEquals(PackageListing.Read(new FileInfo(path)).Files.Keys))
            throw new Refused($"Archieve kann die Dateinamen in „{package.Name}“ nicht sicher lesen. Packe die Version neu und versuche es noch einmal.");
        CheckMemory(list.Dictionary, $"Zum Entpacken von „{package.Name}“", "");
        return new Source(package, path, stamps, list);
    }

    private async Task<ArchiveList> ListAsync(string archive, string name, CancellationToken ct)
    {
        try
        {
            return await sevenZip.ListAsync(archive, ct);
        }
        catch (ArchiveTooLargeException)
        {
            throw new Refused($"„{name}“ enthält zu viele Dateien, um es umzuwandeln.");
        }
    }

    /// <summary>Makes the update that turns the version before into the complete one, and verifies it.</summary>
    /// <param name="sources">The packages of the version before, then the complete version.</param>
    private async Task MakeUpdateAsync(
        StorageJob job, List<Source> sources, string path, string work, string package, CancellationToken ct)
    {
        var (source, complete) = (sources[^1], sources[^1].Package);
        var reader = new Reader(sevenZip, Reporter(job.Id, "compare", sources.Sum(s => s.ContentSize)));
        var old = new Dictionary<string, HashedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var earlier in sources[..^1])
        {
            var content = await reader.ReadAsync(earlier.Path, earlier.List, ct);
            Apply(old, content, earlier.Package.From is not null);
        }
        var newest = await reader.ReadAsync(source.Path, source.List, ct);
        var wanted = newest.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changed = newest.Files.Where(f => !old.TryGetValue(f.Path, out var before) || before.Hash != f.Hash).ToList();
        var deleted = old.Values.Where(f => !wanted.ContainsKey(f.Path)).Select(f => f.Path)
            .Order(StringComparer.Ordinal).ToList();

        var changedSize = changed.Sum(f => f.Size);
        var dictionary = CheckPackingMemory(job.Target, changedSize);
        // The changed files, and as much again for the package.
        CheckSpace(path, 2 * changedSize);

        var files = Prepare(job, path, work);
        jobs.Progress(job.Id, "extract", null);
        await ExtractAsync(source, changed, work, files, ct);

        // What arrived is what gets packed.
        var arrived = await new Reader(sevenZip, Reporter(job.Id, "extract", changedSize)).ReadAsync(files, null, ct);
        if (arrived.Files.Count != changed.Count || !Matches(arrived.Files, wanted))
            throw new Refused("Beim Entpacken kam nicht an, was im Archiv steht. Es wurde nichts geändert.");

        var names = changed.Select(f => f.Path).ToList();
        // An update without anything would not be a package.
        if (deleted.Count > 0 || changed.Count == 0)
        {
            var list = Path.Join(files, PackageListing.DeletionList);
            await File.WriteAllTextAsync(list, string.Concat(deleted.Select(d => d + "\n")), new UTF8Encoding(false), ct);
            File.SetLastWriteTimeUtc(list, complete.ChangedAt);
            names.Add(PackageListing.DeletionList);
        }

        if (GamePackages.IsArchive(job.Target))
            await PackAsync(job, files, work, names, package, dictionary, complete.ChangedAt, ct);
        else
            Directory.Move(files, package);

        var update = await VerifyAsync(job, package, changedSize, ct);
        var result = new Dictionary<string, HashedFile>(old, StringComparer.OrdinalIgnoreCase);
        Apply(result, update, true);
        if (result.Count != wanted.Count || !Matches(result.Values, wanted))
            throw new Refused("Das Update ergibt nicht dieselben Dateien wie die vollständige Version. Es wurde verworfen.");
    }

    /// <summary>
    /// Makes the same package in another format and verifies it. A folder is packed right where it lies, an archive
    /// that becomes a folder is unpacked to its place at once.
    /// </summary>
    private async Task RepackAsync(
        StorageJob job, Source source, string path, string work, string package, CancellationToken ct)
    {
        var size = source.ContentSize;
        // The list of deleted files of an update is a file like any other here.
        var content = await new Reader(sevenZip, Reporter(job.Id, "compare", size), keepsList: true)
            .ReadAsync(source.Path, source.List, ct);
        var isArchive = GamePackages.IsArchive(job.Target);
        if (content.Files.Count == 0 && (!isArchive || content.EmptyFolders.Count == 0))
            throw new Refused($"„{source.Package.Name}“ enthält keine Dateien.");
        // A client loads an unpacked version file by file and would leave them out.
        if (!isArchive && content.EmptyFolders.Count > 0)
            throw new Refused($"„{source.Package.Name}“ enthält leere Ordner, zum Beispiel „{content.EmptyFolders[0]}“. Entpackt würden sie beim Installieren fehlen.");

        var dictionary = CheckPackingMemory(job.Target, size);
        // The package takes at most as much as its content. Between two archives, that is unpacked first.
        CheckSpace(path, source.List is not null && isArchive ? 2 * size : size);

        var files = Prepare(job, path, work);
        var from = source.Path;
        if (source.List is not null)
        {
            from = isArchive ? files : package;
            jobs.Progress(job.Id, "extract", null);
            await sevenZip.ExtractAsync(source.Path, null, from, ct);
        }
        if (isArchive)
        {
            List<string> names = [.. content.Files.Select(f => f.Path), .. content.EmptyFolders];
            await PackAsync(job, from, work, names, package, dictionary, source.Package.ChangedAt, ct);
        }

        var result = await VerifyAsync(job, package, size, ct, keepsList: true);
        if (!result.Files.Select(f => (f.Path, f.Hash)).ToHashSet().SetEquals(content.Files.Select(f => (f.Path, f.Hash)))
            || !result.EmptyFolders.ToHashSet().SetEquals(content.EmptyFolders))
            throw new Refused("Das neue Paket enthält nicht dieselben Dateien und Ordner wie das alte. Es wurde verworfen.");
    }

    /// <summary>Makes the work folder of a job.</summary>
    /// <returns>The folder for unpacked files.</returns>
    private static string Prepare(StorageJob job, string path, string work)
    {
        StorageOriginals.Create(path, "work", job.Id.ToString("N"));
        Directory.CreateDirectory(Path.Join(work, "package"));
        return Directory.CreateDirectory(Path.Join(work, "files")).FullName;
    }

    /// <returns>The dictionary for packing this much into the target.</returns>
    private int CheckPackingMemory(string target, long size)
    {
        var packing = settings.Packing;
        var dictionary = packing.DictionaryFor(size);
        if (target.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
            CheckMemory(packing.MemoryFor(dictionary, size), "Zum Packen",
                " Wähle bei „7z packen“ ein kleineres Wörterbuch oder weniger Threads.");
        return dictionary;
    }

    private static void CheckSpace(string path, long size)
    {
        var needed = size + DiskMargin;
        if (new DriveInfo(path).AvailableFreeSpace is var free && free < needed)
            throw new Refused($"Zu wenig Platz: Zum Umwandeln sind etwa {Size(needed)} frei nötig, vorhanden sind {Size(free)}.");
    }

    private async Task PackAsync(
        StorageJob job, string from, string work, List<string> names, string package, int dictionary, DateTime changedAt,
        CancellationToken ct)
    {
        jobs.Progress(job.Id, "pack", 0);
        var listFile = Path.Join(work, "pack.txt");
        await WriteListAsync(listFile, names, ct);
        await sevenZip.PackAsync(
            from, listFile, package, settings.Packing, dictionary, p => jobs.Progress(job.Id, "pack", p), ct);
        // Versions that cannot be compared by their names are sorted by date.
        File.SetLastWriteTimeUtc(package, changedAt);
    }

    private async Task<HashedContent> VerifyAsync(
        StorageJob job, string package, long size, CancellationToken ct, bool keepsList = false)
    {
        jobs.Progress(job.Id, "verify", null);
        var list = File.Exists(package) ? await ListAsync(package, job.Target, ct) : null;
        return await new Reader(sevenZip, Reporter(job.Id, "verify", size), keepsList).ReadAsync(package, list, ct);
    }

    private static void Apply(Dictionary<string, HashedFile> files, HashedContent content, bool isUpdate)
    {
        if (isUpdate)
            foreach (var path in content.Deleted)
                files.Remove(path);
        foreach (var file in content.Files)
            files[file.Path] = file;
    }

    private static bool Matches(IEnumerable<HashedFile> files, Dictionary<string, HashedFile> wanted) =>
        files.All(f => wanted.TryGetValue(f.Path, out var other) && other.Hash == f.Hash);

    private async Task ExtractAsync(
        Source source, List<HashedFile> changed, string work, string target, CancellationToken ct)
    {
        // An empty list would make 7-Zip unpack everything.
        if (changed.Count == 0)
            return;
        if (source.List is not null)
        {
            var listFile = Path.Join(work, "extract.txt");
            await WriteListAsync(listFile, changed.Select(f => f.Path), ct);
            await sevenZip.ExtractAsync(source.Path, listFile, target, ct);
            return;
        }
        foreach (var file in changed)
        {
            ct.ThrowIfCancellationRequested();
            var copy = Path.Join(target, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            var original = Path.Join(source.Path, file.Path);
            // Keeps the permissions, among them the one to run a program on Linux.
            File.Copy(original, copy);
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(original));
        }
    }

    // In quotes, so that 7-Zip does not cut off spaces.
    private static Task WriteListAsync(string file, IEnumerable<string> names, CancellationToken ct) =>
        File.WriteAllTextAsync(file, string.Concat(names.Select(n => $"\"{n}\"\n")), new UTF8Encoding(false), ct);

    private async Task SwapAsync(
        StorageJob job, ArchieveDb db, Game game, string path, string package,
        List<(string Path, List<FileStamp> Stamps)> sources, GamePackage complete, bool isFormat, CancellationToken ct)
    {
        var target = Path.Join(path, job.Target);
        var originalsFolder = StorageOriginals.FolderOf(path);
        var kept = Path.Join(originalsFolder, complete.Name);
        var original = Path.Join(path, complete.Name);
        var manifest = StorageOriginals.ManifestOf(path, complete.Name);
        var moved = new List<(string From, string To)>();
        var deadline = time.GetUtcNow() + MaxWait;

        while (true)
        {
            while (!downloads.IsIdle(job.GameId, complete.Name))
            {
                if (time.GetUtcNow() >= deadline)
                    throw new Refused($"„{complete.Name}“ wird die ganze Zeit heruntergeladen. Archieve hat nach {MaxWait.TotalHours} Stunden aufgegeben. Versuche es später noch einmal.");
                jobs.Progress(job.Id, "downloads", null);
                await Task.Delay(TimeSpan.FromMilliseconds(200), time, ct);
            }
            ct.ThrowIfCancellationRequested();

            var isBusy = false;
            // From here on it is finished, also if somebody cancels.
            await media.UpdateAsync(db, game, () =>
            {
                if (isBusy = !downloads.IsIdle(job.GameId, complete.Name))
                    return Task.CompletedTask;
                if (folder.PathOf(game.Folder) != path || sources.Any(s => !Path.Exists(s.Path) || !StorageOriginals.StampsOf(s.Path).SequenceEqual(s.Stamps)))
                    throw new Refused("Die Versionen haben sich während des Umwandelns geändert. Prüfe den Ordner noch einmal.");
                if (!originals.IsFree(path, job.Target))
                    throw new Refused($"„{job.Target}“ gibt es inzwischen schon. Archieve überschreibt nichts.");
                StorageOriginals.Create(path, "originals");
                if (File.Exists(kept) || Directory.Exists(kept))
                    throw new Refused($"Von „{complete.Name}“ wird schon ein Original aufbewahrt. Stelle es wieder her oder lösche es.");
                if (isFormat)
                    CheckSameOrder(game, complete, job.Target, package);

                var record = new OriginalManifest(
                    time.GetUtcNow().UtcDateTime, complete.Size, job.Target, StorageOriginals.StampsOf(package));
                try
                {
                    // Every state in between is fine: first the update joins the original, then the original leaves.
                    Move(package, target);
                    moved.Add((package, target));
                    // Before the original moves, so that it is never kept without one.
                    StorageOriginals.Write(path, complete.Name, record);
                    Move(original, kept);
                    moved.Add((original, kept));
                }
                catch
                {
                    MoveBack();
                    throw;
                }
                media.RememberPackages(db, game);
                return Task.CompletedTask;
            }, CancellationToken.None, rollback: MoveBack);
            if (!isBusy)
                return;
        }

        void MoveBack()
        {
            foreach (var (from, to) in Enumerable.Reverse(moved))
            {
                try
                {
                    Move(to, from);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(e, "{File} could not be moved back.", to);
                }
            }
            if (moved.Count > 0 && Path.Exists(original))
                File.Delete(manifest);
            moved.Clear();
        }
    }

    // Versions that cannot be compared by their names are sorted by date, and that of a folder is the one of its
    // newest file, which an archive need not have.
    private void CheckSameOrder(Game game, GamePackage source, string target, string package)
    {
        if (GamePackages.IsArchive(target))
            return;
        var found = packages.PackagesOf(game.Folder);
        var changedAt = new DateTime(StorageOriginals.StampsOf(package).Max(s => s.Ticks), DateTimeKind.Utc);
        var after = found.Select(p => p.Name == source.Name
                // Not as an archive, whose name would lose ".2" of "v1.2".
                ? GamePackages.Renamed(p with { IsArchive = false }, target) with { ChangedAt = changedAt }
                : p)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (!Order(found).SequenceEqual(Order(after)))
            throw new Refused("Als Ordner würde Archieve die Versionen anders sortieren. Lege zuerst die Reihenfolge der Versionen dieses Spiels fest und versuche es noch einmal.");

        IEnumerable<(string, string?, bool)> Order(List<GamePackage> list) =>
            GamePackages.ContentOf(list, game.VersionOrder, game.HiddenVersions).Versions
                .Select(v => (v.System, v.Version, v.IsNewest));
    }

    // Neither overwrites.
    private static void Move(string from, string to)
    {
        if (Directory.Exists(from))
            Directory.Move(from, to);
        else
            File.Move(from, to);
    }

    // The update would take it for its own list, and the file would be gone.
    private static void CheckNoDeletionList(string version, IEnumerable<string> names)
    {
        if (names.Contains(PackageListing.DeletionList, StringComparer.OrdinalIgnoreCase))
            throw new Refused($"„{version}“ enthält selbst eine Datei „{PackageListing.DeletionList}“. Diesen Namen braucht Archieve für Updates. Entferne die Datei aus der Version oder benenne sie um.");
    }

    private static void CheckMemory(long needed, string purpose, string advice)
    {
        if (ServerMemory.Limit() is { } limit && needed > limit)
            throw new Refused(
                $"{purpose} sind etwa {Size(needed)} Arbeitsspeicher nötig, dieser Server darf höchstens {Size(limit)} nutzen.{advice}");
    }

    // Without ICU there is no German format.
    private static string Size(long bytes)
    {
        var (value, unit) = bytes >= 1L << 30 ? (bytes / (double)(1L << 30), "GB") : (bytes / (double)(1L << 20), "MB");
        return $"{value.ToString("0.#", CultureInfo.InvariantCulture).Replace('.', ',')} {unit}";
    }

    private Action<long> Reporter(Guid id, string step, long total)
    {
        long done = 0;
        var reported = -1L;
        return bytes =>
        {
            done += bytes;
            var percent = total > 0 ? Math.Min(100, done * 100 / total) : 100;
            if (percent != reported)
                jobs.Progress(id, step, (reported = percent) / 100.0);
        };
    }

    /// <summary>A file of a package by its content.</summary>
    private record HashedFile(string Path, long Size, string Hash);

    /// <param name="EmptyFolders">Folders with neither a file nor a folder in them.</param>
    private record HashedContent(List<HashedFile> Files, List<string> Deleted, List<string> EmptyFolders);

    /// <summary>Reads the content of packages and counts the bytes for the progress.</summary>
    private sealed class Reader(SevenZip sevenZip, Action<long> count, bool keepsList = false)
    {
        private readonly byte[] _buffer = new byte[1 << 20];

        /// <summary>
        /// Hashes every file of a package and reads its list of deleted files, unless that counts as a file.
        /// </summary>
        /// <param name="list">Of an archive, null for a folder.</param>
        public async Task<HashedContent> ReadAsync(string package, ArchiveList? list, CancellationToken ct)
        {
            var files = new List<HashedFile>();
            var deleted = new List<string>();
            var folders = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (list is null)
            {
                var root = new DirectoryInfo(package);
                var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
                foreach (var entry in root.EnumerateFileSystemInfos("*", all))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new Refused("Eine Version enthält Verknüpfungen. Solche Versionen kann Archieve nicht umwandeln.");
                    if (entry is not FileInfo file)
                    {
                        folders.Add(Path.GetRelativePath(root.FullName, entry.FullName).Replace(Path.DirectorySeparatorChar, '/'));
                        continue;
                    }
                    await using var content = file.OpenRead();
                    await AddAsync(GameFiles.PathIn(root, file), content, file.Length, null);
                }
            }
            else
            {
                if (list.Entries.Any(e => e.IsRefused))
                    throw new Refused("Ein Archiv ist verschlüsselt oder enthält Verknüpfungen. Das kann Archieve nicht umwandeln.");
                folders.AddRange(list.Entries.Where(e => e.IsFolder).Select(e => e.Name));
                await sevenZip.ReadAllAsync(package, async output =>
                {
                    foreach (var entry in list.Entries.Where(e => !e.IsFolder))
                        await AddAsync(entry.Name, output, entry.Size, entry.Size > 0 ? entry.Crc ?? throw Split() : null);
                    if (await output.ReadAsync(_buffer.AsMemory(0, 1), ct) > 0)
                        throw Split();
                }, ct);
            }
            // Folders that hold something show in the paths of what they hold.
            var filled = files.Select(f => f.Path).Concat(folders)
                .SelectMany(p => p.Select((c, i) => (c, i)).Where(x => x.c == '/').Select(x => p[..x.i]))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var empty = folders.Where(f => !filled.Contains(f)).Distinct(StringComparer.Ordinal).ToList();
            foreach (var name in empty)
                CheckName(name);
            return new HashedContent(files, deleted, empty);

            async Task AddAsync(string name, Stream content, long size, uint? expected)
            {
                CheckName(name);
                var isList = !keepsList && name.Equals(PackageListing.DeletionList, StringComparison.OrdinalIgnoreCase);
                if (isList && size > PackageListing.MaxListBytes)
                    throw new InvalidDataException("The list of deleted files is too large.");

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var text = new MemoryStream();
                uint crc = 0;
                for (var left = size; left > 0;)
                {
                    var read = await content.ReadAsync(_buffer.AsMemory(0, (int)Math.Min(left, _buffer.Length)), ct);
                    if (read == 0)
                        throw Split();
                    hash.AppendData(_buffer, 0, read);
                    if (expected is not null)
                        crc = Crc32.Append(crc, _buffer.AsSpan(0, read));
                    if (isList)
                        text.Write(_buffer, 0, read);
                    left -= read;
                    count(read);
                }
                // Proves that the stream was cut at the right places.
                if (expected is not null && crc != expected)
                    throw Split();
                if (isList)
                    deleted.AddRange(PackageListing.Deletions(() => new MemoryStream(text.ToArray()), text.Length));
                else
                    files.Add(new HashedFile(name, size, Convert.ToHexStringLower(hash.GetHashAndReset())));
            }

            // The same rules as the client's, so that nothing leads out of a folder.
            void CheckName(string name)
            {
                if (name.Split('/').Any(p => p.Length == 0 || p[^1] is '.' or ' ' || StorageNames.IsDevice(p)
                    || p.Any(c => c is ':' or '\\' || char.IsControl(c))))
                    throw new Refused($"Eine Version enthält eine Datei oder einen Ordner mit ungültigem Namen: „{name}“.");
                if (!seen.Add(name))
                    throw new Refused("Eine Version enthält Dateien, die sich nur in der Groß- und Kleinschreibung unterscheiden.");
            }

            static Refused Split() => new("Ein Archiv ließ sich nicht fehlerfrei lesen. Ist es beschädigt?");
        }
    }
}
