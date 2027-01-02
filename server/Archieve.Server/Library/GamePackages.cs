using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>A download of a game: an archive, a folder with an unpacked version, or the game's folder itself.</summary>
/// <param name="Name">Name of the archive or folder. Empty if the files lie directly in the game's folder.</param>
/// <param name="Version">Null if the name does not tell.</param>
/// <param name="From">The version that an incremental update needs. Null for a complete version.</param>
/// <param name="System">"windows", "linux" or "mac".</param>
public record GamePackage(
    string Name, string? Version, string? From, string System, bool IsArchive, long Size, DateTime ChangedAt);

/// <summary>One installable version of a game for one system.</summary>
/// <param name="Packages">What has to be installed in this order: a complete version, then perhaps updates.</param>
/// <param name="IsNewest">The newest of the offered versions of its system.</param>
/// <param name="IsOffered">No admin has hidden it.</param>
public record GameVersion(
    string? Version, string System, bool IsNewest, long Size, List<string> Packages, bool IsOffered = true)
{
    /// <summary>Names that this version had before it was renamed, see <see cref="Data.Game.RenamedVersions"/>.</summary>
    public List<string> Formerly { get; init; } = [];
}

/// <summary>The versions and packages found in a game's folder.</summary>
/// <param name="Versions">Empty if there is nothing that can be installed, for example only a disc image.</param>
public record GameContent(List<GameVersion> Versions, List<GamePackage> Packages, bool IsSortedByHand);

/// <summary>
/// Finds out what is in a game's folder. "v1.2.7z" is complete, "v1.1-to-v1.2.7z" an update, and
/// "-linux" or "-mac" at the end names the system. Archives and folders follow the same rule.
/// </summary>
public partial class GamePackages(GamesFolder folder)
{
    public static readonly string[] Systems = ["windows", "linux", "mac"];

    // Only for the game's folder itself. One that cannot be read must not look like one without versions.
    private static readonly EnumerationOptions OwnEntries = new()
    {
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>Reads a game's folder and arranges its packages into versions.</summary>
    /// <param name="game">The key of the game, see <see cref="GamesFolder"/>.</param>
    /// <param name="order">See <see cref="Data.Game.VersionOrder"/>.</param>
    /// <param name="hidden">See <see cref="Data.Game.HiddenVersions"/>.</param>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    /// <exception cref="UnauthorizedAccessException">See above.</exception>
    public GameContent Read(string game, List<string>? order, List<HiddenVersion>? hidden = null) =>
        ContentOf(PackagesOf(game), order, hidden);

    /// <summary>Arranges the packages of a game into versions.</summary>
    public static GameContent ContentOf(List<GamePackage> packages, List<string>? order, List<HiddenVersion>? hidden = null) =>
        new(VersionsOf(packages, order, hidden ?? []), packages, order is not null);

    /// <summary>
    /// Notes in the game what the library needs to know about its packages. A guess about what to start is dropped
    /// once the packages, their order or what is hidden changed.
    /// </summary>
    /// <returns>True if something changed.</returns>
    public static bool Remember(Game game, List<GamePackage> packages)
    {
        var described = JsonSerializer.Serialize(new
        {
            Packages = packages.Select(p => new { p.Name, p.Size, p.ChangedAt.Ticks }),
            Order = game.VersionOrder ?? [],
            game.HiddenVersions,
        });
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(described)))[..16];
        if (key == game.PackagesKey)
            return false;
        var versions = ContentOf(packages, game.VersionOrder, game.HiddenVersions).Versions;
        game.Offered = [.. versions.Where(v => v.IsNewest).Select(v => new OfferedSystem(v.System, v.Packages[^1]))];
        game.HasHidden = versions.Any(v => !v.IsOffered);
        game.PackagesKey = key;
        (game.StartGuess, game.StartGuessState) = (null, null);
        return true;
    }

    /// <summary>Soundtracks, manuals and the like, which are not needed to play.</summary>
    public static bool IsExtra(string name) => name[0] is '.' or '_' || GameExtras.IsFolder(name)
        || name.Equals(GameMedia.NfoName, StringComparison.OrdinalIgnoreCase) || NoPartOfTheGame().IsMatch(name);

    public static bool IsArchive(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".7z" or ".zip";

    /// <summary>The downloads that a game's folder offers.</summary>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    /// <exception cref="UnauthorizedAccessException">See above.</exception>
    public List<GamePackage> PackagesOf(string game)
    {
        var path = folder.PathOf(game);
        if (new FileInfo(path) is { Exists: true } single)
            return [new GamePackage(single.Name, null, null, "windows", true, single.Length, single.LastWriteTimeUtc)];

        var root = new DirectoryInfo(path);
        var archives = root.EnumerateFiles("*", OwnEntries)
            .Where(f => IsArchive(f.Name) && !IsExtra(f.Name))
            .Select(f => Named(f.Name, Path.GetFileNameWithoutExtension(f.Name), true, f.Length, f.LastWriteTimeUtc));
        var unpacked = root.EnumerateDirectories("*", OwnEntries)
            .Where(d => IsVersionFolder(d.Name))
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

    /// <summary>What the name of an archive, without its extension, or of a folder says.</summary>
    public static (string Version, string? From, string System) ParseLabel(string label)
    {
        var match = Label().Match(label);
        var system = match.Groups["system"] is { Success: true } s ? s.Value.ToLowerInvariant() : "windows";
        var from = match.Groups["from"] is { Success: true } f ? f.Value : null;
        return (match.Groups["version"].Value, from, system);
    }

    /// <summary>Whether a folder of this name in a game's folder counts as a version.</summary>
    public static bool IsVersionFolder(string name) => VersionFolder().IsMatch(name) && !IsExtra(name);

    /// <summary>What a package is read as under another name.</summary>
    public static GamePackage Renamed(GamePackage package, string name)
    {
        var label = package.IsArchive ? Path.GetFileNameWithoutExtension(name) : name;
        return Named(name, label, package.IsArchive, package.Size, package.ChangedAt);
    }

    private static GamePackage Named(string name, string label, bool isArchive, long size, DateTime changedAt)
    {
        var (version, from, system) = ParseLabel(label);
        return new GamePackage(name, version, from, system, isArchive, size, changedAt);
    }

    /// <summary>A setup or a disc image has to be installed first, which Archieve cannot do yet.</summary>
    private static bool IsPlayable(List<FileInfo> files) =>
        !files.Any(f => f.Extension.ToLowerInvariant() is ".iso" or ".mdf" or ".nrg")
        && files.Any(f => f.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !Setup().IsMatch(f.Name));

    private static List<GameVersion> VersionsOf(List<GamePackage> packages, List<string>? order, List<HiddenVersion> hidden) =>
        [.. packages.GroupBy(p => p.System).OrderBy(g => Array.IndexOf(Systems, g.Key))
            .SelectMany(g => VersionsForSystem(g, order, hidden))];

    // A hidden version stays a possible base of updates, it is only not offered itself.
    private static List<GameVersion> VersionsForSystem(
        IEnumerable<GamePackage> packages, List<string>? order, List<HiddenVersion> hidden)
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

        var sorted = Arrange([.. plans.Keys.Order(AgeOf(plans, outdated))], AgeOf(plans, outdated), order);
        var newest = sorted.FirstOrDefault(version => IsOffered(plans[version][^1]));
        return [.. sorted.Select(version => (Plan: plans[version], IsNewest: version == newest)).Select(v => new GameVersion(
            v.Plan[^1].Version, v.Plan[^1].System, v.IsNewest, v.Plan.Sum(step => step.Size), [.. v.Plan.Select(step => step.Name)],
            IsOffered(v.Plan[^1])))];

        bool IsOffered(GamePackage last) => !hidden.Any(h => h.System == last.System
            && string.Equals(h.Version ?? "", last.Version ?? "", StringComparison.OrdinalIgnoreCase));

        void Add(string version, List<GamePackage> plan)
        {
            if (plans.TryAdd(version, plan))
                open.Enqueue(version);
        }
    }

    /// <summary>Compares two versions, the newer one comes first.</summary>
    private static Comparer<string> AgeOf(Dictionary<string, List<GamePackage>> plans, HashSet<string> outdated)
    {
        // "v1.9" and "v1.10" can be compared, "b434572" and "v1.0.1o" cannot. Then what an update leads
        // away from is older, and otherwise the date of the file decides.
        var numbers = plans.Keys.ToDictionary(v => v, v => Number().Match(v), StringComparer.OrdinalIgnoreCase);
        if (numbers.Values.All(m => m.Success)
            && numbers.Values.Select(m => m.Groups["prefix"].Value.ToLowerInvariant()).Distinct().Count() == 1)
            return Comparer<string>.Create((a, b) => CompareNumbers(numbers[b], numbers[a]));
        return Comparer<string>.Create((a, b) => outdated.Contains(a) != outdated.Contains(b)
            ? outdated.Contains(a).CompareTo(outdated.Contains(b))
            : plans[b][^1].ChangedAt.CompareTo(plans[a][^1].ChangedAt));
    }

    private static int CompareNumbers(Match a, Match b)
    {
        var (left, right) = (Parts(a), Parts(b));
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var difference = left.ElementAtOrDefault(i).CompareTo(right.ElementAtOrDefault(i));
            if (difference != 0)
                return difference;
        }
        return string.Compare(a.Groups["suffix"].Value, b.Groups["suffix"].Value, StringComparison.OrdinalIgnoreCase);

        static BigInteger[] Parts(Match m) =>
            [.. m.Groups["numbers"].Value.Split('.').Select(n => BigInteger.Parse(n, CultureInfo.InvariantCulture))];
    }

    /// <summary>The order of the admin, with versions that came later put in where they belong by their age.</summary>
    private static List<string> Arrange(List<string> versions, Comparer<string> age, List<string>? order)
    {
        if (order is null)
            return versions;
        var result = order.SelectMany(o => versions.Where(v => v.Equals(o, StringComparison.OrdinalIgnoreCase))).Distinct().ToList();
        foreach (var version in versions.Except(result).ToList())
        {
            var older = result.FindIndex(r => age.Compare(version, r) < 0);
            result.Insert(older < 0 ? result.Count : older, version);
        }
        return result;
    }

    // "v1.0.1o" or "b25839": a prefix, numbers and perhaps a letter.
    [GeneratedRegex(@"^(?<prefix>[a-z]*[-_ .]?)(?<numbers>\d+(?:\.\d+)*)(?<suffix>[a-z]?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Number();

    // Both sides of "-to-" need a digit, so that a title such as "Way-to-Go" is no update.
    [GeneratedRegex(@"^(?:(?<from>.*\d.*?)-to-(?=.*\d))?(?<version>.+?)(?:-(?<system>linux|mac))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Label();

    // Only folders that are clearly named after a version. Others belong to an unpacked game.
    [GeneratedRegex(@"^(?:(?:v|b|version|build|update)[-_ .]?\d|\d+\.\d)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolder();

    [GeneratedRegex(@"^(?:installer|crack)$| - (?:soundtrack|ost|handbuch|manual|artbook|extras?|bonus)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoPartOfTheGame();

    [GeneratedRegex(@"(?<![a-z])(?:setup|install(?:er)?|unins\d*)(?![a-z])| - (?:dlc|patch|update|add-?on)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Setup();
}
