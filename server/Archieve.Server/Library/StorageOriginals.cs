using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>The size and time of a file, by which a change shows.</summary>
/// <param name="Path">In the package, empty for an archive.</param>
public record FileStamp(string Path, long Size, long Ticks);

/// <summary>What lies next to a kept original.</summary>
/// <param name="Size">Of the original.</param>
/// <param name="ReplacedBy">Name of the update that took its place.</param>
/// <param name="Replacement">How Archieve wrote that update.</param>
public record OriginalManifest(DateTime MovedAt, long Size, string ReplacedBy, List<FileStamp> Replacement);

/// <summary>A kept original of a game.</summary>
/// <param name="CanRestore">False if something else has its name meanwhile.</param>
public record OriginalInfo(
    Guid GameId, string Title, string Name, long Size, DateTime MovedAt, string ReplacedBy, bool CanRestore);

public record OriginalsSummary(int Count, long Size);

/// <summary>
/// The complete versions that updates have replaced, in ".archieve/originals" in the folder of their game. They are
/// only moved and deleted, never rewritten. What else lies there is left alone.
/// </summary>
public class StorageOriginals(GamesFolder folder, IServiceScopeFactory scopes, ILogger<StorageOriginals> logger)
{
    private const string Originals = "originals";
    private const string Work = "work";
    private const string Suffix = ".archieve.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string FolderOf(string game) => Path.Join(game, GameFiles.OwnFolder, Originals);

    public static string WorkOf(string game) => Path.Join(game, GameFiles.OwnFolder, Work);

    public static string ManifestOf(string game, string name) => Path.Join(FolderOf(game), name + Suffix);

    /// <summary>Makes a folder below ".archieve", which must not be a link that leads elsewhere.</summary>
    /// <exception cref="IOException">It is one, or it cannot be made.</exception>
    public static string Create(string game, params string[] parts)
    {
        var path = game;
        foreach (var part in parts.Prepend(GameFiles.OwnFolder))
        {
            path = Path.Join(path, part);
            var folder = Directory.CreateDirectory(path);
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"{path} is a link.");
        }
        return path;
    }

    /// <summary>Removes the folders of Archieve in a game that hold nothing.</summary>
    public static void Tidy(string game)
    {
        foreach (var path in new[] { WorkOf(game), FolderOf(game), Path.Join(game, GameFiles.OwnFolder) })
        {
            try
            {
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                    Directory.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An empty folder that stays does no harm.
                return;
            }
        }
    }

    public static void Write(string game, string name, OriginalManifest manifest) =>
        File.WriteAllText(ManifestOf(game, name), JsonSerializer.Serialize(manifest, Json));

    /// <summary>
    /// Points the manifests that name a package as their replacement to the one that has the same content under
    /// another name now, so that restoring them still removes it. A package that was changed meanwhile stays named.
    /// </summary>
    public void Repoint(string game, string from, List<FileStamp> stamps, string to, List<FileStamp> now)
    {
        foreach (var (name, manifest) in In(game).Where(o => o.Manifest.ReplacedBy == from && o.Manifest.Replacement.SequenceEqual(stamps)))
        {
            try
            {
                Write(game, name, manifest with { ReplacedBy = to, Replacement = now });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "The manifest of {Original} cannot be written.", name);
            }
        }
    }

    /// <summary>The files of a package, a single one for an archive.</summary>
    public static List<FileStamp> StampsOf(string path)
    {
        if (new FileInfo(path) is { Exists: true } file)
            return [new FileStamp("", file.Length, file.LastWriteTimeUtc.Ticks)];
        var root = new DirectoryInfo(path);
        var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        return [.. root.EnumerateFiles("*", all)
            .Select(f => new FileStamp(GameFiles.PathIn(root, f), f.Length, f.LastWriteTimeUtc.Ticks))
            .OrderBy(s => s.Path, StringComparer.Ordinal)];
    }

    /// <summary>The kept originals in one game's folder with their manifests.</summary>
    public List<(string Name, OriginalManifest Manifest)> In(string game)
    {
        var found = new List<(string, OriginalManifest)>();
        try
        {
            var root = new DirectoryInfo(FolderOf(game));
            // A link could lead anywhere, and what lies there would be deleted.
            if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || root.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return found;
            foreach (var file in root.EnumerateFiles("*" + Suffix, new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                var name = file.Name[..^Suffix.Length];
                var original = Path.Join(root.FullName, name);
                if (name is "" or "." or ".." || !File.Exists(original) && !Directory.Exists(original)
                    || Read(file) is not { ReplacedBy.Length: > 0, Replacement: not null } manifest)
                    continue;
                found.Add((name, manifest));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "The originals in {Folder} cannot be read.", game);
        }
        return found;
    }

    private OriginalManifest? Read(FileInfo file)
    {
        try
        {
            return JsonSerializer.Deserialize<OriginalManifest>(File.ReadAllText(file.FullName), Json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "{File} cannot be read.", file.FullName);
            return null;
        }
    }

    /// <summary>Every game that is there, with its folder.</summary>
    public List<(Guid Id, string Title, string Path)> Games()
    {
        using var scope = scopes.CreateScope();
        var games = scope.ServiceProvider.GetRequiredService<ArchieveDb>().Games.AsNoTracking()
            .Where(g => !g.IsMissing).Select(g => new { g.Id, g.Title, g.Folder }).ToList();
        var result = new List<(Guid, string, string)>();
        foreach (var game in games)
        {
            try
            {
                result.Add((game.Id, game.Title, folder.PathOf(game.Folder)));
            }
            catch (IOException)
            {
                // Its games folder is not there at the moment.
            }
        }
        return result;
    }

    public OriginalsSummary Summary()
    {
        var all = Games().SelectMany(g => In(g.Path)).ToList();
        return new OriginalsSummary(all.Count, all.Sum(o => o.Manifest.Size));
    }

    public List<OriginalInfo> List() =>
        [.. Games().SelectMany(g => In(g.Path).Select(o => new OriginalInfo(
                g.Id, g.Title, o.Name, o.Manifest.Size, o.Manifest.MovedAt, o.Manifest.ReplacedBy, IsFree(g.Path, o.Name))))
            .OrderBy(o => o.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Whether nothing in the game's folder has this name.</summary>
    public bool IsFree(string game, string name)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(game).Any(e => StorageNames.SameName(Path.GetFileName(e), name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
