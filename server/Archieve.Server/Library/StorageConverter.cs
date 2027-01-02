using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Turns complete versions into updates, one at a time in the background. Everything is made in ".archieve/work" in
/// the game's folder and compared with the original by content. Only then the update takes its place, and the
/// original is kept, see <see cref="StorageOriginals"/>.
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
                Guid.NewGuid(), w.GameId, games[w.GameId].Title, "convert", w.Current, w.Target, StorageJob.Waiting, null, null,
                versions[w.GameId].Packages.FirstOrDefault(p => p.Name == w.Current)?.Size ?? 0, null, null)),
            // Versions are listed newest first.
            job => versions.TryGetValue(job.GameId, out var known)
                ? known.Versions.FindIndex(v => v.Packages[^1] == job.Current)
                : 0);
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
    /// <returns>The size of the update.</returns>
    private async Task<long> ConvertAsync(StorageJob job, CancellationToken ct)
    {
        jobs.Progress(job.Id, "compare", null);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var game = await db.Games.SingleOrDefaultAsync(g => g.Id == job.GameId && !g.IsMissing, ct)
            ?? throw new Refused("Dieses Spiel gibt es nicht mehr.");
        var rules = settings.Current;
        var packing = settings.Packing;
        var path = folder.PathOf(game.Folder);
        var conversion = check.Propose(game, rules, job.Current, job.Target, ct) ?? throw new Refused(Changed);
        var (previous, complete) = (conversion.Previous, conversion.Complete);

        var sources = previous.Append(complete)
            .Select(p => (Package: p, Path: Path.Join(path, p.Name), Stamps: StorageOriginals.StampsOf(Path.Join(path, p.Name))))
            .ToList();
        var listings = new Dictionary<string, ArchiveList>();
        foreach (var source in sources.Where(s => s.Package.IsArchive))
        {
            ArchiveList list;
            try
            {
                list = listings[source.Path] = await sevenZip.ListAsync(source.Path, ct);
            }
            catch (ArchiveTooLargeException)
            {
                throw new Refused($"„{source.Package.Name}“ enthält zu viele Dateien, um es umzuwandeln.");
            }
            if (list.UnknownMethod is { } method)
                throw new Refused($"„{source.Package.Name}“ ist mit „{method}“ gepackt, das kennt Archieve nicht. Packe die Version neu und versuche es noch einmal.");
            if (source.Package == complete)
                CheckNoDeletionList(complete.Name, list.Entries.Select(e => e.Name));
            // Old ZIPs do not say how names are encoded. If two programs read them differently, so may the client.
            if (!list.Entries.Where(e => !e.IsFolder && e.Name != PackageListing.DeletionList).Select(e => e.Name).ToHashSet()
                .SetEquals(PackageListing.Read(new FileInfo(source.Path)).Files.Keys))
                throw new Refused($"Archieve kann die Dateinamen in „{source.Package.Name}“ nicht sicher lesen. Packe die Version neu und versuche es noch einmal.");
            CheckMemory(list.Dictionary, $"Zum Entpacken von „{source.Package.Name}“", "");
        }

        if (!complete.IsArchive)
            CheckNoDeletionList(complete.Name, Directory.EnumerateFiles(sources[^1].Path).Select(f => Path.GetFileName(f)));

        var total = sources.Sum(s => listings.TryGetValue(s.Path, out var list)
            ? list.Entries.Sum(e => e.Size)
            : s.Stamps.Sum(f => f.Size));
        var reader = new Reader(sevenZip, Reporter(job.Id, "compare", total));
        var old = new Dictionary<string, HashedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources[..^1])
        {
            var content = await reader.ReadAsync(source.Path, listings.GetValueOrDefault(source.Path), ct);
            Apply(old, content, source.Package.From is not null);
        }
        var newest = await reader.ReadAsync(sources[^1].Path, listings.GetValueOrDefault(sources[^1].Path), ct);
        var wanted = newest.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changed = newest.Files.Where(f => !old.TryGetValue(f.Path, out var before) || before.Hash != f.Hash).ToList();
        var deleted = old.Values.Where(f => !wanted.ContainsKey(f.Path)).Select(f => f.Path)
            .Order(StringComparer.Ordinal).ToList();

        var changedSize = changed.Sum(f => f.Size);
        var dictionary = packing.DictionaryFor(changedSize);
        if (job.Target.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
            CheckMemory(packing.MemoryFor(dictionary, changedSize), "Zum Packen",
                " Wähle bei „7z packen“ ein kleineres Wörterbuch oder weniger Threads.");
        // The changed files, and as much again for the package.
        var needed = 2 * changedSize + DiskMargin;
        if (new DriveInfo(path).AvailableFreeSpace is var free && free < needed)
            throw new Refused($"Zu wenig Platz: Zum Umwandeln sind etwa {Size(needed)} frei nötig, vorhanden sind {Size(free)}.");

        var work = Path.Join(StorageOriginals.WorkOf(path), job.Id.ToString("N"));
        try
        {
            StorageOriginals.Create(path, "work", job.Id.ToString("N"));
            var files = Directory.CreateDirectory(Path.Join(work, "files")).FullName;
            jobs.Progress(job.Id, "extract", null);
            await ExtractAsync(sources[^1].Path, listings.ContainsKey(sources[^1].Path), changed, work, files, ct);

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

            jobs.Progress(job.Id, "pack", 0);
            var package = Path.Join(Directory.CreateDirectory(Path.Join(work, "package")).FullName, job.Target);
            var isArchive = GamePackages.IsArchive(job.Target);
            if (isArchive)
            {
                var listFile = Path.Join(work, "pack.txt");
                await WriteListAsync(listFile, names, ct);
                await sevenZip.PackAsync(files, listFile, package, packing, dictionary, p => jobs.Progress(job.Id, "pack", p), ct);
                // Versions that cannot be compared by their names are sorted by date.
                File.SetLastWriteTimeUtc(package, complete.ChangedAt);
            }
            else
                Directory.Move(files, package);

            jobs.Progress(job.Id, "verify", null);
            var packed = isArchive ? await sevenZip.ListAsync(package, ct) : null;
            var update = await new Reader(
                sevenZip, Reporter(job.Id, "verify", changedSize)).ReadAsync(package, packed, ct);
            var result = new Dictionary<string, HashedFile>(old, StringComparer.OrdinalIgnoreCase);
            Apply(result, update, true);
            if (result.Count != wanted.Count || !Matches(result.Values, wanted))
                throw new Refused("Das Update ergibt nicht dieselben Dateien wie die vollständige Version. Es wurde verworfen.");

            var newSize = StorageOriginals.StampsOf(package).Sum(s => s.Size);
            var saving = complete.Size > 0 ? Math.Floor((complete.Size - newSize) * 100.0 / complete.Size) : 0;
            if (saving < rules.MinSaving)
                throw new Refused(
                    $"Das Update ist mit {Size(newSize)} nicht um mindestens {rules.MinSaving} % kleiner als die vollständige Version mit {Size(complete.Size)}. Es wurde verworfen.");

            await SwapAsync(job, db, game, path, package, sources.ConvertAll(s => (s.Path, s.Stamps)), complete, ct);
            check.Resolve([(job.GameId, "update", job.Current)]);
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
        string source, bool isArchive, List<HashedFile> changed, string work, string target, CancellationToken ct)
    {
        // An empty list would make 7-Zip unpack everything.
        if (changed.Count == 0)
            return;
        if (isArchive)
        {
            var listFile = Path.Join(work, "extract.txt");
            await WriteListAsync(listFile, changed.Select(f => f.Path), ct);
            await sevenZip.ExtractAsync(source, listFile, target, ct);
            return;
        }
        foreach (var file in changed)
        {
            ct.ThrowIfCancellationRequested();
            var copy = Path.Join(target, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            var original = Path.Join(source, file.Path);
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
        List<(string Path, List<FileStamp> Stamps)> sources, GamePackage complete, CancellationToken ct)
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

    private record HashedContent(List<HashedFile> Files, List<string> Deleted);

    /// <summary>Reads the content of packages and counts the bytes for the progress.</summary>
    private sealed class Reader(SevenZip sevenZip, Action<long> count)
    {
        private readonly byte[] _buffer = new byte[1 << 20];

        /// <summary>Hashes every file of a package and reads its list of deleted files.</summary>
        /// <param name="list">Of an archive, null for a folder.</param>
        public async Task<HashedContent> ReadAsync(string package, ArchiveList? list, CancellationToken ct)
        {
            var files = new List<HashedFile>();
            var deleted = new List<string>();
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
                        continue;
                    await using var content = file.OpenRead();
                    await AddAsync(GameFiles.PathIn(root, file), content, file.Length, null);
                }
            }
            else
            {
                if (list.Entries.Any(e => e.IsRefused))
                    throw new Refused("Ein Archiv ist verschlüsselt oder enthält Verknüpfungen. Das kann Archieve nicht umwandeln.");
                await sevenZip.ReadAllAsync(package, async output =>
                {
                    foreach (var entry in list.Entries.Where(e => !e.IsFolder))
                        await AddAsync(entry.Name, output, entry.Size, entry.Size > 0 ? entry.Crc ?? throw Split() : null);
                    if (await output.ReadAsync(_buffer.AsMemory(0, 1), ct) > 0)
                        throw Split();
                }, ct);
            }
            return new HashedContent(files, deleted);

            async Task AddAsync(string name, Stream content, long size, uint? expected)
            {
                // The same rules as the client's, so that nothing leads out of a folder.
                if (name.Split('/').Any(p => p.Length == 0 || p[^1] is '.' or ' ' || StorageNames.IsDevice(p)
                    || p.Any(c => c is ':' or '\\' || char.IsControl(c))))
                    throw new Refused($"Eine Version enthält eine Datei mit ungültigem Namen: „{name}“.");
                if (!seen.Add(name))
                    throw new Refused("Eine Version enthält Dateien, die sich nur in der Groß- und Kleinschreibung unterscheiden.");
                var isList = name.Equals(PackageListing.DeletionList, StringComparison.OrdinalIgnoreCase);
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

            static Refused Split() => new("Ein Archiv ließ sich nicht fehlerfrei lesen. Ist es beschädigt?");
        }
    }
}
