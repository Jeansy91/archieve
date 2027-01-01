using System.Text.RegularExpressions;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

public record GamesFolder(string Path);

/// <param name="Name">The title and perhaps the edition, still as the folder or file spells them.</param>
/// <param name="Cover">A picture the admin put into the game's folder or next to its archive.</param>
public record FoundGame(string Name, long Size, FileInfo? Cover);

public record ScanResult(int Added, int Missing, int Total);

/// <summary>Brings the database in line with the games folder.</summary>
public partial class LibraryScanner(
    GamesFolder folder, PictureStore covers, CoverFetcher fetcher, IServiceScopeFactory scopes, TimeProvider time,
    ILogger<LibraryScanner> logger)
{
    // Folders that a NAS or an operating system puts next to the games.
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "#recycle", "#snapshot", "$RECYCLE.BIN", "System Volume Information", "lost+found",
    };

    private static readonly string[] ArchiveExtensions = [".zip", ".7z"];
    private static readonly string[] PictureExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private static readonly HashSet<string> CoverNames = new(
        from name in (string[])["cover", "folder"]
        from extension in PictureExtensions
        select name + extension, StringComparer.OrdinalIgnoreCase);

    // Links inside a game are not followed: they could lead in circles.
    private static readonly EnumerationOptions AllFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly EnumerationOptions OwnFiles = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Returns null if a scan is already running.</summary>
    /// <exception cref="IOException">The games folder cannot be read. Nothing was changed.</exception>
    /// <exception cref="UnauthorizedAccessException">See above.</exception>
    public async Task<ScanResult?> ScanAsync()
    {
        if (!await _lock.WaitAsync(0))
            return null;
        try
        {
            // Measuring many large folders takes a while, so it happens before the database is touched.
            var result = await SaveAsync(await Task.Run(ReadFolder));
            fetcher.Start();
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The games by the name of their folder or archive.</summary>
    private Dictionary<string, FoundGame> ReadFolder()
    {
        var root = new DirectoryInfo(folder.Path);
        var found = root.EnumerateDirectories()
            .Where(d => !d.Name.StartsWith('.') && !SystemFolders.Contains(d.Name))
            .ToDictionary(d => d.Name, d => new FoundGame(
                d.Name,
                d.EnumerateFiles("*", AllFiles).Sum(f => f.Length),
                d.EnumerateFiles("*", OwnFiles).Where(f => CoverNames.Contains(f.Name)).MinBy(f => f.Name)));

        var files = root.EnumerateFiles("*", OwnFiles).Where(f => !f.Name.StartsWith('.')).ToList();
        var pictures = files.Where(f => HasExtension(f, PictureExtensions))
            .OrderBy(f => f.Name).ToLookup(NameWithoutExtension, StringComparer.OrdinalIgnoreCase);
        foreach (var archive in files.Where(f => HasExtension(f, ArchiveExtensions)))
        {
            var name = NameWithoutExtension(archive);
            found.Add(archive.Name, new FoundGame(name, archive.Length, pictures[name].FirstOrDefault()));
        }
        return found;
    }

    private static bool HasExtension(FileInfo file, string[] extensions) =>
        extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase);

    private static string NameWithoutExtension(FileInfo file) => Path.GetFileNameWithoutExtension(file.Name);

    private async Task<ScanResult> SaveAsync(Dictionary<string, FoundGame> found)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var known = await db.Games.ToDictionaryAsync(g => g.Folder);
        var now = time.GetUtcNow().UtcDateTime;
        int added = 0, missing = 0;

        foreach (var (key, entry) in found)
        {
            if (!known.TryGetValue(key, out var game))
            {
                var (title, edition) = NamesFor(entry.Name);
                game = new Game { Title = title, Edition = edition, Folder = key, AddedAt = now };
                db.Games.Add(game);
                added++;
            }
            if (game.IsMissing)
                added++;
            game.IsMissing = false;
            game.Size = entry.Size;
            if (game.DetailsSource is null)
                game.DetailsCheckedAt = null;
            await UpdateCoverAsync(game, entry.Cover);
        }

        foreach (var game in known.Values.Where(g => !g.IsMissing && !found.ContainsKey(g.Folder)))
        {
            game.IsMissing = true;
            missing++;
        }

        await db.SaveChangesAsync();
        return new ScanResult(added, missing, found.Count);
    }

    private async Task UpdateCoverAsync(Game game, FileInfo? file)
    {
        const string own = "folder:";
        if (file is { Length: <= PictureStore.MaxBytes })
        {
            var source = $"{own}{file.Name}:{file.Length}:{file.LastWriteTimeUtc.Ticks}";
            if (game.CoverSource == source)
                return;
            try
            {
                if (await covers.SaveAsync(game.Id, await File.ReadAllBytesAsync(file.FullName)))
                {
                    game.CoverSource = source;
                    return;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "The cover of {Game} could not be copied.", game.Title);
            }
        }
        if (game.CoverSource?.StartsWith(own, StringComparison.Ordinal) == true)
            game.CoverSource = null;
        // Scanning by hand is also the way to look again for what was not found before.
        if (game.CoverSource is null)
            game.CoverCheckedAt = null;
    }

    /// <summary>"Gothic_II_(Gold_Edition)" becomes the title "Gothic II" and the edition "Gold Edition".</summary>
    private static (string Title, string? Edition) NamesFor(string folder)
    {
        var name = string.Join(' ', folder.Split(['_', ' '], StringSplitOptions.RemoveEmptyEntries));
        if (EditionAtEnd().Match(name) is { Success: true } match)
            return (match.Groups["title"].Value, match.Groups["edition"].Value.Trim());
        return (name.Length > 0 ? name : folder, null);
    }

    // Other brackets, such as a version or a year, stay in the title.
    [GeneratedRegex(@"^(?<title>.*\S) ?[(\[](?<edition>[^()\[\]]*\b(edition|goty)\b[^()\[\]]*)[)\]]$", RegexOptions.IgnoreCase)]
    private static partial Regex EditionAtEnd();
}
