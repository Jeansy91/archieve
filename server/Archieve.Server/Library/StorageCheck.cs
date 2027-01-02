using System.Text.Json.Serialization;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>One deviation from the <see cref="StorageRules"/>.</summary>
/// <param name="Title">Of the game.</param>
/// <param name="Kind">"folder", "name", "update", "format" or "note".</param>
/// <param name="Reason">The web app has the German text.</param>
/// <param name="Current">Name of the folder or package. Empty if the files lie directly in the game's folder.</param>
/// <param name="Target">What it should be called, null if nothing can be proposed.</param>
/// <param name="TargetSize">An estimate.</param>
/// <param name="Saving">In percent.</param>
/// <param name="CanConvert">The server can turn the version into <paramref name="Target"/> now.</param>
public record StorageFinding(
    Guid GameId, string Title, string Kind, string Reason, string? System, string Current, string? Target = null,
    long? Size = null, long? TargetSize = null, int? Changed = null, int? Deleted = null, int? Saving = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CanConvert = false);

/// <summary>What the page about the game files shows.</summary>
/// <param name="Memory">Bytes that this server may use at most, null if unknown.</param>
/// <param name="CanPack">False if 7-Zip is missing.</param>
public record StorageReport(
    StorageRules Rules, bool IsChecking, DateTime? CheckedAt, List<StorageFinding> Findings, PackSettings Packing,
    long? Memory, bool CanPack, OriginalsSummary Originals, List<StorageJob> Jobs);

/// <summary>A version that the check proposes to turn into an update or into another format.</summary>
/// <param name="Previous">
/// The packages of the version before, in the order they are installed. Empty if only the format changes.
/// </param>
/// <param name="Complete">The package to convert. For another format, this may be an update.</param>
public record Conversion(StorageFinding Finding, List<GamePackage> Previous, GamePackage Complete);

/// <summary>
/// Looks for deviations from the rules, one check at a time in the background, and keeps the last result. It only
/// reads: nothing in the games folders is changed. What <see cref="StorageRenamer"/> may fix of it, it takes from
/// here, so that both say the same.
/// </summary>
public class StorageCheck(
    StorageSettings settings, GamesFolder folder, GamePackages packages, StorageJobs jobs, SevenZip sevenZip,
    StorageOriginals originals, IServiceScopeFactory scopes, TimeProvider time, ILogger<StorageCheck> logger)
    : BackgroundService
{
    private static readonly string[] Kinds = ["folder", "name", "update", "format", "note"];

    private record Result(StorageRules Rules, DateTime CheckedAt, List<StorageFinding> Findings);

    private record ListingKey(string Path, long Size, long Ticks);

    private readonly SemaphoreSlim _signal = new(0);
    private readonly Lock _lock = new();
    private bool _isRequested;
    private bool _isChecking;
    private bool _wasStarted;
    private Result? _last;
    // Counts the renames, so that a check which began before one does not bring back what it fixed.
    private int _fixed;

    // Only the one running check touches these. Listing archives on a network drive takes long.
    private readonly Dictionary<ListingKey, PackageListing> _listings = [];
    private readonly HashSet<ListingKey> _used = [];

    /// <summary>The last result, without anything that other rules than the current ones have found.</summary>
    public StorageReport Report()
    {
        // Looking for originals reads folders, which must not hold up the check.
        var summary = originals.Summary();
        lock (_lock)
        {
            var rules = settings.Current;
            var last = _last?.Rules == rules ? _last : null;
            return new StorageReport(
                rules, _isChecking, last?.CheckedAt, last?.Findings ?? [], settings.Packing, ServerMemory.Limit(),
                sevenZip.IsAvailable, summary, jobs.Snapshot());
        }
    }

    /// <summary>Starts a check, unless one is running.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (!_isChecking)
                Request();
        }
    }

    /// <summary>Starts a check if there never was one.</summary>
    public void StartFirst()
    {
        lock (_lock)
        {
            if (!_wasStarted)
                Request();
        }
    }

    /// <summary>Something changed: a running check is not enough, another one has to follow.</summary>
    public void Again()
    {
        lock (_lock)
            Request();
    }

    /// <summary>Takes what was just renamed out of the last result and requests a new check.</summary>
    public void Resolve(IReadOnlyCollection<(Guid GameId, string Kind, string Current)> renamed)
    {
        lock (_lock)
        {
            _fixed++;
            if (_last is not null)
                _last = _last with
                {
                    Findings = [.. _last.Findings.Where(f => !renamed.Contains((f.GameId, f.Kind, f.Current)))],
                };
            Request();
        }
    }

    private void Request()
    {
        (_isRequested, _isChecking, _wasStarted) = (true, true, true);
        if (_signal.CurrentCount == 0)
            _signal.Release();
    }

    private bool TakeRequest()
    {
        lock (_lock)
        {
            (_isChecking, _isRequested) = (_isRequested, false);
            return _isChecking;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (true)
        {
            await _signal.WaitAsync(ct);
            while (TakeRequest())
            {
                try
                {
                    int fixedBefore;
                    lock (_lock)
                        fixedBefore = _fixed;
                    if (await CheckAsync(settings.Current, ct) is { } result)
                        lock (_lock)
                            if (fixedBefore == _fixed)
                                _last = result;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(e, "Checking the storage of the games failed.");
                }
            }
        }
    }

    /// <returns>Null if the rules changed meanwhile.</returns>
    private async Task<Result?> CheckAsync(StorageRules rules, CancellationToken ct)
    {
        List<Game> games;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync(ct);
        }

        _used.Clear();
        var findings = new List<StorageFinding>();
        // The names that lie in each games folder, null for one that cannot be reached.
        var roots = new Dictionary<string, List<string>?>();
        var renames = new List<(string Root, StorageFinding Finding, bool IsTaken)>();
        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();
            if (settings.Current != rules)
                return null;
            var (root, name) = Split(game.Folder);
            if (!roots.TryGetValue(root, out var neighbours))
                roots[root] = neighbours = NamesIn(root);
            // A single archive is allowed and has no version.
            if (neighbours is null || File.Exists(folder.PathOf(game.Folder)))
                continue;

            if (FolderTarget(rules, game) is { } wanted)
                renames.Add((root, new StorageFinding(game.Id, game.Title, "folder", "pattern", null, name, wanted),
                    neighbours.Any(n => StorageNames.SameName(n, wanted))));

            try
            {
                findings.AddRange(CheckVersions(game, rules, ct));
            }
            // A damaged drive or folder can fail in many ways. It must not spoil the check of the others.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "The folder of {Game} cannot be read.", game.Title);
                findings.Add(new StorageFinding(game.Id, game.Title, "note", "unreadable", null, name));
            }
        }

        var wantedTwice = renames.GroupBy(r => (r.Root, StorageNames.Compose(r.Finding.Target!).ToUpperInvariant()))
            .Where(g => g.Count() > 1).SelectMany(g => g.Select(r => r.Finding)).ToHashSet();
        findings.AddRange(renames.Select(r => r.IsTaken || wantedTwice.Contains(r.Finding)
            ? r.Finding with { Reason = "taken" }
            : r.Finding));

        foreach (var unused in _listings.Keys.Where(k => !_used.Contains(k)).ToList())
            _listings.Remove(unused);

        return new Result(rules, time.GetUtcNow().UtcDateTime,
        [
            .. findings.OrderBy(f => Array.IndexOf(Kinds, f.Kind))
                .ThenBy(f => f.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Current, StringComparer.OrdinalIgnoreCase),
        ]);
    }

    /// <summary>The key of a game as what stands for its games folder, "" or "name/", and the name in there.</summary>
    public static (string Root, string Name) Split(string key)
    {
        var start = key.IndexOf('/') + 1;
        return (key[..start], key[start..]);
    }

    /// <summary>What the pattern wants the folder of a game to be called, null if there is nothing to change.</summary>
    public static string? FolderTarget(StorageRules rules, Game game) =>
        rules.FolderPattern is { } pattern && game.IsAssigned
            && StorageNames.FolderName(pattern, game.Title, game.Edition, game.Year) is { } wanted
            && !StorageNames.SameName(wanted, Split(game.Folder).Name)
            ? wanted
            : null;

    private List<string>? NamesIn(string prefix)
    {
        try
        {
            var path = prefix == "" ? folder.Path : folder.PathOf(prefix);
            return [.. Directory.EnumerateFileSystemEntries(path).Select(p => Path.GetFileName(p))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "The games folder \"{Folder}\" cannot be reached. Its games are not checked.", prefix);
            return null;
        }
    }

    private List<StorageFinding> CheckVersions(Game game, StorageRules rules, CancellationToken ct)
    {
        var found = packages.PackagesOf(game.Folder);
        // Files directly in the game's folder have no name.
        var named = found.Where(p => p.Name != "").ToList();
        var checks = ChecksOf(game, named);
        var findings = new List<StorageFinding>();
        var finding = FindingsOf(game);

        CheckNames(game, named, checks, findings, finding);
        CheckFormat(rules, folder.PathOf(game.Folder), found, checks, findings, finding);
        CheckUpdates(game, rules, found, checks, findings, finding, p => ListingOf(game, p), null, ct);
        DropSupersededFormats(findings);
        return findings;
    }

    private static Func<string, string, GamePackage, string?, StorageFinding> FindingsOf(Game game) =>
        (kind, reason, package, target) =>
            new(game.Id, game.Title, kind, reason, package.System, package.Name, target, package.Size);

    /// <summary>
    /// What the rules propose for one game right now, read fresh from its folder. Null if this conversion is not
    /// among it (any more).
    /// </summary>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    public Conversion? Propose(Game game, StorageRules rules, string current, string target, CancellationToken ct)
    {
        var found = packages.PackagesOf(game.Folder);
        var proposals = new List<Conversion>();
        var path = folder.PathOf(game.Folder);
        // A single archive has no versions.
        if (!File.Exists(path))
        {
            var checks = ChecksOf(game, [.. found.Where(p => p.Name != "")]);
            var findings = new List<StorageFinding>();
            CheckFormat(rules, path, found, checks, findings, FindingsOf(game));
            CheckUpdates(
                game, rules, found, checks, findings, FindingsOf(game),
                p => Listing(Path.Join(path, p.Name), p.IsArchive), proposals, ct);
            DropSupersededFormats(findings);
            proposals.AddRange(findings.Where(f => f.Kind == "format" && f.CanConvert)
                .Select(f => new Conversion(f, [], found.First(p => p.Name == f.Current))));
        }
        return proposals.Find(p => p.Finding.Current == current && p.Finding.Target == target);
    }

    private static PackageListing Listing(string path, bool isArchive) =>
        PackageListing.Read(isArchive ? new FileInfo(path) : new DirectoryInfo(path));

    private static Dictionary<string, LabelCheck> ChecksOf(Game game, List<GamePackage> named)
    {
        var titles = new[] { game.Title, LibraryScanner.TitleInName(game.Folder) };
        return named.ToDictionary(p => p.Name, p => StorageNames.CheckLabel(LabelOf(p), titles));
    }

    /// <summary>What versions should be called instead, and whether that name is not free.</summary>
    /// <param name="found">The packages of the game.</param>
    /// <param name="path">Of the game's folder.</param>
    public static List<(GamePackage Package, string Target, bool IsTaken)> NameTargets(
        Game game, List<GamePackage> found, string path)
    {
        var named = found.Where(p => p.Name != "").ToList();
        return NameTargets(named, ChecksOf(game, named), path);
    }

    private static List<(GamePackage Package, string Target, bool IsTaken)> NameTargets(
        List<GamePackage> named, Dictionary<string, LabelCheck> checks, string path)
    {
        var targets = named.Where(p => checks[p.Name].Suggestion is not null)
            .Select(p => (Package: p, Target: checks[p.Name].Suggestion + ExtensionOf(p))).ToList();
        var entries = targets.Count == 0 ? []
            : Directory.EnumerateFileSystemEntries(path).Select(p => Path.GetFileName(p)).ToList();
        return [.. targets.Select(t => (t.Package, t.Target,
            entries.Any(e => e != t.Package.Name && StorageNames.SameName(e, t.Target))
                || targets.Count(o => StorageNames.SameName(o.Target, t.Target)) > 1))];
    }

    private static string LabelOf(GamePackage package) =>
        package.IsArchive ? Path.GetFileNameWithoutExtension(package.Name) : package.Name;

    private static string ExtensionOf(GamePackage package) => package.IsArchive ? Path.GetExtension(package.Name) : "";

    private static string FormatOf(GamePackage package) =>
        package.IsArchive ? ExtensionOf(package)[1..].ToLowerInvariant() : StorageSettings.Unpacked;

    /// <summary>Null if a folder of this name would not be seen as a version.</summary>
    private static string? TargetName(string label, string extension) =>
        extension != "" || GamePackages.IsVersionFolder(label) ? label + extension : null;

    private void CheckNames(
        Game game, List<GamePackage> named, Dictionary<string, LabelCheck> checks, List<StorageFinding> findings,
        Func<string, string, GamePackage, string?, StorageFinding> finding)
    {
        foreach (var (package, target, isTaken) in NameTargets(named, checks, folder.PathOf(game.Folder)))
            findings.Add(finding("name", isTaken ? "taken" : "schema", package, target));
        findings.AddRange(named.Where(p => checks[p.Name].IsUnclear).Select(p => finding("name", "unclear", p, null)));
    }

    // What becomes an update gets the format of the rules with that.
    private static void DropSupersededFormats(List<StorageFinding> findings)
    {
        var updated = findings.Where(f => f.Kind == "update").Select(f => f.Current).ToHashSet();
        findings.RemoveAll(f => f.Kind == "format" && updated.Contains(f.Current));
    }

    private static void CheckFormat(
        StorageRules rules, string path, List<GamePackage> found, Dictionary<string, LabelCheck> checks,
        List<StorageFinding> findings, Func<string, string, GamePackage, string?, StorageFinding> finding)
    {
        if (rules.Format == StorageSettings.AnyFormat)
            return;
        var extension = rules.Format == StorageSettings.Unpacked ? "" : "." + rules.Format;
        // Files directly in the game's folder are unpacked already.
        var others = found.Where(p => (p.Name == "" ? StorageSettings.Unpacked : FormatOf(p)) != rules.Format).ToList();
        var entries = others.Count == 0 || File.Exists(path) ? []
            : Directory.EnumerateFileSystemEntries(path).Select(p => Path.GetFileName(p)).ToList();
        foreach (var package in others)
        {
            var target = package.Name == ""
                ? null
                : TargetName(checks[package.Name].Suggestion ?? LabelOf(package), extension);
            // Only a name that fits stays as it is, and nothing is overwritten.
            var canConvert = target is not null && checks[package.Name] == LabelCheck.Fits
                && !entries.Any(e => StorageNames.SameName(e, target));
            findings.Add(finding("format", "format", package, target) with { CanConvert = canConvert });
        }
    }

    private void CheckUpdates(
        Game game, StorageRules rules, List<GamePackage> found, Dictionary<string, LabelCheck> checks,
        List<StorageFinding> findings, Func<string, string, GamePackage, string?, StorageFinding> finding,
        Func<GamePackage, PackageListing> listingOf, List<Conversion>? proposals, CancellationToken ct)
    {
        foreach (var system in found.GroupBy(p => p.System))
        {
            var reachable = system.Where(p => p.From is null).Select(p => p.Version ?? "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var updates = system.Where(p => p.From is not null).ToList();
            bool grown;
            do
            {
                grown = false;
                foreach (var update in updates.Where(u => reachable.Contains(u.From!)))
                    grown |= reachable.Add(update.Version!);
            }
            while (grown);
            findings.AddRange(updates.Where(u => !reachable.Contains(u.From!))
                .Select(u => finding("note", "baseMissing", u, u.From)));
        }
        if (!rules.Incremental)
            return;

        var unreadable = new HashSet<string>();
        // With names outside the scheme, "1.0" next to "v1.2" for example, the order goes by updates and dates
        // and may be backwards. Until they are fixed, no version of that system is compared.
        var unsettled = found.Where(p => p.Name != "" && checks[p.Name] != LabelCheck.Fits).Select(p => p.System).ToHashSet();
        var versions = GamePackages.ContentOf(found, game.VersionOrder, game.HiddenVersions).Versions;
        var systems = versions.Where(v => v.Version?.Any(char.IsAsciiDigit) == true && !unsettled.Contains(v.System))
            .GroupBy(v => v.System);
        foreach (var oldestFirst in systems.Select(system => system.Reverse()
            .Select(v => v.Packages.Select(name => found.First(p => p.Name == name && p.System == v.System)).ToList())
            .ToList()))
        {
            var start = oldestFirst.FindIndex(plan => plan[^1].From is null);
            for (var i = start + 1; start >= 0 && i < oldestFirst.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (previous, plan) = (oldestFirst[i - 1], oldestFirst[i]);
                var complete = plan[^1];
                if (complete.From is not null)
                    continue;
                if (found.Any(p => p.System == complete.System
                    && string.Equals(p.From, previous[^1].Version, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Version, complete.Version, StringComparison.OrdinalIgnoreCase)))
                {
                    findings.Add(finding("note", "redundant", complete, null));
                    continue;
                }
                Compare(game, rules, previous, complete, findings, finding, listingOf, proposals, unreadable);
            }
        }
    }

    private void Compare(
        Game game, StorageRules rules, List<GamePackage> previous, GamePackage complete, List<StorageFinding> findings,
        Func<string, string, GamePackage, string?, StorageFinding> finding, Func<GamePackage, PackageListing> listingOf,
        List<Conversion>? proposals, HashSet<string> unreadable)
    {
        var read = new List<(GamePackage Package, PackageListing Listing)>();
        foreach (var package in previous.Append(complete))
        {
            if (unreadable.Contains(package.Name))
                return;
            try
            {
                read.Add((package, listingOf(package)));
            }
            // A damaged archive can make the parser fail in any way, even with a NullReferenceException.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "{Package} of {Game} cannot be looked into.", package.Name, game.Title);
                unreadable.Add(package.Name);
                findings.Add(finding("note", "unreadable", package, null));
                return;
            }
        }

        var (older, newer) = (read[..^1], read[^1].Listing);
        var old = new Dictionary<string, ListedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (package, listing) in older)
        {
            if (package.From is not null)
                foreach (var path in listing.Deleted)
                    old.Remove(path);
            foreach (var (path, file) in listing.Files)
                old[path] = file;
        }
        var namedFolders = older.SelectMany(o => o.Listing.Folders).ToList();
        var filledFolders = FoldersOf(old.Keys, []);
        var oldFolders = FoldersOf(old.Keys, namedFolders);
        var newFolders = FoldersOf(newer.Files.Keys, []);

        var all = older.Select(o => o.Listing).Append(newer).ToList();
        if (all.Any(l => l.HasLink || l.IsEncrypted || l.HasTwins)
            || newer.Folders.Any(f => !newFolders.Contains(f) && (!oldFolders.Contains(f)
                // The client removes a folder that an update empties, unless an empty one stays below.
                || filledFolders.Contains(f) && !namedFolders.Any(e => !filledFolders.Contains(e)
                    && e.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase)))))
        {
            findings.Add(finding("note", "notPossible", complete, null));
            return;
        }

        var changed = newer.Files.Where(f => !old.TryGetValue(f.Key, out var before) || !before.IsSame(f.Value))
            .Select(f => f.Value).ToList();
        var deleted = old.Keys.Count(path => !newer.Files.ContainsKey(path));
        var estimate = FormatOf(complete) switch
        {
            "zip" => changed.Sum(f => f.Stored),
            // A 7z says nothing about single files, so the whole archive's ratio has to do.
            "7z" => newer.Files.Values.Sum(f => f.Size) is > 0 and var total
                ? (long)((double)changed.Sum(f => f.Size) * complete.Size / total)
                : 0,
            _ => changed.Sum(f => f.Size),
        };
        var saving = complete.Size > 0 ? (int)Math.Max(0, Math.Floor((complete.Size - estimate) * 100.0 / complete.Size)) : 0;

        if (saving < rules.MinSaving)
        {
            findings.Add(finding("note", "smallSaving", complete, null) with { TargetSize = estimate, Saving = saving });
            return;
        }
        var suffix = complete.System == "windows" ? "" : "-" + complete.System;
        var extension = rules.Format switch
        {
            StorageSettings.AnyFormat => ExtensionOf(complete),
            StorageSettings.Unpacked => "",
            var format => "." + format,
        };
        var target = TargetName($"{previous[^1].Version}-to-{complete.Version}{suffix}", extension);
        var proposal = finding("update", "convertible", complete, target) with
        {
            TargetSize = estimate, Changed = changed.Count, Deleted = deleted, Saving = saving,
            CanConvert = target is not null,
        };
        findings.Add(proposal);
        proposals?.Add(new Conversion(proposal, previous, complete));
    }

    private static HashSet<string> FoldersOf(IEnumerable<string> files, IEnumerable<string> named)
    {
        var folders = named.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                folders.Add(path[..slash]);
        return folders;
    }

    private PackageListing ListingOf(Game game, GamePackage package)
    {
        var path = Path.Join(folder.PathOf(game.Folder), package.Name);
        if (!package.IsArchive)
            return Listing(path, false);

        var file = new FileInfo(path);
        var key = new ListingKey(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        if (!_listings.TryGetValue(key, out var listing))
            _listings[key] = listing = PackageListing.Read(file);
        _used.Add(key);
        return listing;
    }
}
