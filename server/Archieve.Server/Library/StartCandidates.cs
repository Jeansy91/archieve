using System.IO.Compression;
using Archieve.Server.Data;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;

namespace Archieve.Server.Library;

/// <summary>A program that could start the game.</summary>
/// <param name="Path">Relative to the installed game, with "/".</param>
/// <param name="IsHelper">Setup, uninstaller, crash reporter and the like.</param>
public record StartCandidate(string Path, bool IsHelper);

/// <summary>The programs found in a game.</summary>
/// <param name="IsComplete">False: an archive could not be looked into.</param>
public record StartCandidateList(List<StartCandidate> Files, bool IsComplete);

/// <summary>
/// The programs in the newest offered version of a game, or in the newest at all if none is offered, likely ones first. Archives are not unpacked, only their lists of
/// files are read. The rules for helpers are those of the client, see "programs.rs".
/// </summary>
public class StartCandidates(GamePackages packages, GameFiles files, ILogger<StartCandidates> logger)
{
    private const int MaxFiles = 500;
    private const int Helper = 3;

    private static readonly string[] Helpers =
        ["unins", "setup", "install", "crash", "redist", "dxweb", "vc_", "dotnet", "updater"];

    private static readonly string[] HelperFolders = ["redist", "directx", "dotnet", "prerequisites", "support"];

    /// <summary>Looks for the programs that could start a game on one system.</summary>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    public StartCandidateList Find(Game game, string system)
    {
        var content = packages.Read(game.Folder, game.VersionOrder, game.HiddenVersions);
        var version = content.Versions.FirstOrDefault(v => v.System == system && v.IsNewest)
            ?? content.Versions.FirstOrDefault(v => v.System == system);
        // Windows does not tell "Game.exe" from "game.exe". A later package replaces the file of an earlier one.
        var found = new Dictionary<string, string>(
            system == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var isComplete = true;
        foreach (var name in version?.Packages ?? [])
        {
            var (names, isRead) = NamesIn(game.Folder, content.Packages.First(p => p.Name == name && p.System == system));
            isComplete &= isRead;
            var programs = names.Select(entry => GameFiles.TryStartFile(entry, out var path) ? path : null)
                .OfType<string>().Where(path => IsProgram(path, system));
            foreach (var path in programs)
                found[path] = path;
        }

        var ranked = found.Values.Select(path => (Path: path, Rank: RankOf(path, game.Title)))
            .OrderBy(f => f.Rank.Fit).ThenBy(f => f.Rank.Depth).ThenBy(f => f.Path.ToLowerInvariant(), StringComparer.Ordinal)
            .Take(MaxFiles);
        return new StartCandidateList([.. ranked.Select(f => new StartCandidate(f.Path, f.Rank.Fit == Helper))], isComplete);
    }

    /// <summary>The names of the files, and whether all of them could be read.</summary>
    private (List<string> Names, bool IsRead) NamesIn(string game, GamePackage package)
    {
        if (!package.IsArchive)
        {
            var list = files.List(game, package.Name);
            return (list?.ConvertAll(f => f.Path) ?? [], list is not null);
        }

        var names = new List<string>();
        var isRead = true;
        // A game can be a single archive, which then is its own package.
        if (files.Find(game, package.Name, package.Name) is not { } archive)
            return (names, false);
        try
        {
            if (archive.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(archive.FullName);
                names.AddRange(zip.Entries.Where(e => !IsLink(e.ExternalAttributes)).Select(e => e.FullName));
            }
            else
            {
                using var sevenZip = SevenZipArchive.Open(archive, new ReaderOptions());
                foreach (var entry in sevenZip.Entries.Where(e => !e.IsDirectory && !IsLink(e.Attrib ?? 0)))
                {
                    isRead &= !entry.IsEncrypted;
                    names.Add(entry.Key ?? "");
                }
            }
        }
        // A damaged archive can make the parser fail in any way, even with a NullReferenceException.
        catch (Exception e)
        {
            logger.LogWarning(e, "The archive {Archive} cannot be looked into.", archive.FullName);
            isRead = false;
        }
        return (names, isRead);
    }

    // The client leaves links out. Both formats keep the Unix mode in the upper half of the attributes.
    private static bool IsLink(int attributes) => (attributes >>> 16 & 0xF000) == 0xA000;

    private static bool IsProgram(string path, string system)
    {
        if (system == "mac")
            return path.Split('/') is [.., var app, var contents, var macOs, _]
                && app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && contents.Equals("Contents", StringComparison.OrdinalIgnoreCase)
                && macOs.Equals("MacOS", StringComparison.OrdinalIgnoreCase);
        var ending = Path.GetExtension(path).ToLowerInvariant();
        return system == "windows" ? ending == ".exe" : ending is ".sh" or ".x86_64" or ".x86" or ".appimage";
    }

    /// <summary>
    /// The program that is clearly the right one, or null if somebody has to choose. Helpers never count. The client
    /// decides the same way, see "obvious" in "programs.rs".
    /// </summary>
    /// <param name="found">Best first, as <see cref="Find"/> returns them.</param>
    public static string? Obvious(List<StartCandidate> found, string title)
    {
        var programs = found.Where(f => !f.IsHelper).Select(f => f.Path).ToList();
        if (programs.Count < 2)
            return programs.FirstOrDefault();
        var best = RankOf(programs[0], title);
        return best.Fit < 2 && best != RankOf(programs[1], title) ? programs[0] : null;
    }

    /// <summary>How well the name fits, then how deep it lies.</summary>
    private static (int Fit, int Depth) RankOf(string path, string title)
    {
        var parts = path.Split('/');
        var stem = parts[^1].LastIndexOf('.') is var dot and >= 0 ? parts[^1][..dot] : parts[^1];
        var (lower, wanted) = (stem.ToLowerInvariant(), title.ToLowerInvariant());
        var (name, plainTitle) = (Plain(stem), Plain(title));
        var fit = name == plainTitle ? 0
            : name.Length > 2 && (name.Contains(plainTitle) || plainTitle.Contains(name)) ? 1
            : 2;
        // "Crash Bandicoot.exe" is not a crash reporter, but "GothicSetup.exe" is an installer.
        var helpers = Helpers.Where(lower.Contains).ToList();
        var isHelper = fit > 0 && helpers.Count > 0 && (fit == 2 || helpers.Any(h => !wanted.Contains(h)))
            || parts[..^1].Any(part => HelperFolders.Any(Plain(part).Contains));
        return (isHelper ? Helper : fit, parts.Length - 1);
    }

    private static string Plain(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
