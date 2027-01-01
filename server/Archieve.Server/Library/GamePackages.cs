using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>A download of a game: an archive, a folder with an unpacked version, or the game's folder itself.</summary>
/// <param name="Name">Name of the archive or folder. Empty if the files lie directly in the game's folder.</param>
/// <param name="Version">Null if the name does not tell.</param>
/// <param name="From">The version that an incremental update needs. Null for a complete version.</param>
/// <param name="System">"windows", "linux" or "mac".</param>
public record GamePackage(
    string Name, string? Version, string? From, string System, bool IsArchive, long Size, DateTime ChangedAt);

/// <param name="Packages">What has to be installed in this order: a complete version, then perhaps updates.</param>
public record GameVersion(string? Version, string System, bool IsNewest, long Size, List<string> Packages);

/// <param name="Versions">Empty if there is nothing that can be installed, for example only a disc image.</param>
public record GameContent(List<GameVersion> Versions, List<GamePackage> Packages);

/// <summary>
/// Finds out what is in a game's folder. "v1.2.7z" is complete, "v1.1-to-v1.2.7z" an update, and
/// "-linux" or "-mac" at the end names the system. Archives and folders follow the same rule.
/// </summary>
public partial class GamePackages(GamesFolder folder)
{
    private static readonly string[] Systems = ["windows", "linux", "mac"];

    private static readonly EnumerationOptions OwnEntries = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <param name="game">Name of the game's folder or archive.</param>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    public GameContent Read(string game)
    {
        var packages = PackagesOf(game);
        return new GameContent(VersionsOf(packages), packages);
    }

    /// <summary>Soundtracks, manuals and the like, which are not needed to play.</summary>
    public static bool IsExtra(string name) => name[0] is '.' or '_' || Extra().IsMatch(name);

    public static bool IsArchive(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".7z" or ".zip";

    private List<GamePackage> PackagesOf(string game)
    {
        var path = Path.Combine(folder.Path, game);
        if (new FileInfo(path) is { Exists: true } single)
            return [new GamePackage(game, null, null, "windows", true, single.Length, single.LastWriteTimeUtc)];

        var root = new DirectoryInfo(path);
        var archives = root.EnumerateFiles("*", OwnEntries)
            .Where(f => IsArchive(f.Name) && !IsExtra(f.Name))
            .Select(f => Named(f.Name, Path.GetFileNameWithoutExtension(f.Name), true, f.Length, f.LastWriteTimeUtc));
        var unpacked = root.EnumerateDirectories("*", OwnEntries)
            .Where(d => VersionFolder().IsMatch(d.Name) && !IsExtra(d.Name))
            .Select(d => (d.Name, Files: d.EnumerateFiles("*", GameFiles.Everything).ToList()))
            .Where(d => d.Files.Count > 0)
            .Select(d => Named(d.Name, d.Name, false, d.Files.Sum(f => f.Length), d.Files.Max(f => f.LastWriteTimeUtc)));
        List<GamePackage> packages = [.. archives.Concat(unpacked).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
        if (packages.Count > 0)
            return packages;

        var loose = GameFiles.LooseFiles(root).ToList();
        return IsPlayable(loose)
            ? [new GamePackage("", null, null, "windows", false, loose.Sum(f => f.Length), loose.Max(f => f.LastWriteTimeUtc))]
            : [];
    }

    private static GamePackage Named(string name, string label, bool isArchive, long size, DateTime changedAt)
    {
        var match = Label().Match(label);
        var system = match.Groups["system"] is { Success: true } s ? s.Value.ToLowerInvariant() : "windows";
        var from = match.Groups["from"] is { Success: true } f ? f.Value : null;
        return new GamePackage(name, match.Groups["version"].Value, from, system, isArchive, size, changedAt);
    }

    /// <summary>A setup or a disc image has to be installed first, which Archieve cannot do yet.</summary>
    private static bool IsPlayable(List<FileInfo> files) =>
        !files.Any(f => f.Extension.ToLowerInvariant() is ".iso" or ".mdf" or ".nrg")
        && files.Any(f => f.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !Setup().IsMatch(f.Name));

    private static List<GameVersion> VersionsOf(List<GamePackage> packages) =>
        [.. packages.GroupBy(p => p.System).OrderBy(g => Array.IndexOf(Systems, g.Key)).SelectMany(VersionsForSystem)];

    private static List<GameVersion> VersionsForSystem(IEnumerable<GamePackage> packages)
    {
        var plans = new Dictionary<string, List<GamePackage>>(StringComparer.OrdinalIgnoreCase);
        var open = new Queue<string>();
        foreach (var complete in packages.Where(p => p.From is null))
            Add(complete.Version ?? "", [complete]);

        var outdated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (open.TryDequeue(out var version))
        {
            foreach (var update in packages.Where(p => version.Equals(p.From, StringComparison.OrdinalIgnoreCase)))
            {
                outdated.Add(version);
                Add(update.Version!, [.. plans[version], update]);
            }
        }

        // Names such as "b434572" and "v1.0.1o" have no order. What an update leads away from is older,
        // and otherwise the date of the file decides.
        var byAge = plans.OrderBy(p => outdated.Contains(p.Key)).ThenByDescending(p => p.Value[^1].ChangedAt).ToList();
        return [.. byAge.Select((p, i) => new GameVersion(
            p.Value[^1].Version, p.Value[^1].System, i == 0, p.Value.Sum(step => step.Size), [.. p.Value.Select(step => step.Name)]))];

        void Add(string version, List<GamePackage> plan)
        {
            if (plans.TryAdd(version, plan))
                open.Enqueue(version);
        }
    }

    // Both sides of "-to-" need a digit, so that a title such as "Way-to-Go" is no update.
    [GeneratedRegex(@"^(?:(?<from>.*\d.*?)-to-(?=.*\d))?(?<version>.+?)(?:-(?<system>linux|mac))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Label();

    // Only folders that are clearly named after a version. Others belong to an unpacked game.
    [GeneratedRegex(@"^(?:(?:v|b|version|build|update)[-_ .]?\d|\d+\.\d)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolder();

    [GeneratedRegex(@"^(?:installer|crack)$| - (?:soundtrack|ost|handbuch|manual|artbook|extras?|bonus)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Extra();

    [GeneratedRegex(@"(?<![a-z])(?:setup|install(?:er)?|unins\d*)(?![a-z])| - (?:dlc|patch|update|add-?on)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Setup();
}
