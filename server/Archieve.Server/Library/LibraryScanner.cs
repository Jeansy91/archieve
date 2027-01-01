using System.Text.RegularExpressions;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <param name="Name">The title and perhaps the edition, still as the folder or file spells them.</param>
/// <param name="Cover">A picture the admin put into the game's folder or next to its archive.</param>
public record FoundGame(string Name, long Size, FileInfo? Cover);

public record ScanResult(int Added, int Missing, int Total);

/// <summary>Brings the database in line with the games folders.</summary>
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

    private static readonly EnumerationOptions OwnFiles = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Returns null if a scan is already running.</summary>
    /// <exception cref="IOException">A games folder cannot be read. Nothing was changed.</exception>
    /// <exception cref="UnauthorizedAccessException">See above.</exception>
    public async Task<ScanResult?> ScanAsync()
    {
        if (!await _lock.WaitAsync(0))
            return null;
        try
        {
            // Measuring many large folders takes a while, so it happens before the database is touched.
            var result = await SaveAsync(await Task.Run(ReadFolders));
            fetcher.Start();
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The games by their key, see <see cref="GamesFolder"/>.</summary>
    private Dictionary<string, FoundGame> ReadFolders()
    {
        var found = ReadFolder(folder.Path);
        if (Directory.Exists(folder.Gog))
            foreach (var (name, game) in ReadFolder(folder.Gog))
                found.Add(GamesFolder.GogKey(name), game);
        return found;
    }

    private static Dictionary<string, FoundGame> ReadFolder(string path)
    {
        var root = new DirectoryInfo(path);
        var found = root.EnumerateDirectories()
            .Where(d => !IsHidden(d.Name) && !SystemFolders.Contains(d.Name))
            .ToDictionary(d => d.Name, d => new FoundGame(
                d.Name,
                d.EnumerateFiles("*", GameFiles.Everything).Sum(f => f.Length),
                d.EnumerateFiles("*", OwnFiles).Where(f => CoverNames.Contains(f.Name)).MinBy(f => f.Name)));

        var files = root.EnumerateFiles("*", OwnFiles).Where(f => !IsHidden(f.Name)).ToList();
        var pictures = files.Where(f => HasExtension(f, PictureExtensions))
            .OrderBy(f => f.Name).ToLookup(NameWithoutExtension, StringComparer.OrdinalIgnoreCase);
        foreach (var archive in files.Where(f => HasExtension(f, ArchiveExtensions)))
        {
            var name = NameWithoutExtension(archive);
            found.Add(archive.Name, new FoundGame(name, archive.Length, pictures[name].FirstOrDefault()));
        }
        return found;
    }

    // "_Redistributables" and the like belong to the games but are none.
    private static bool IsHidden(string name) => name[0] is '.' or '_';

    private static bool HasExtension(FileInfo file, string[] extensions) =>
        extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase);

    private static string NameWithoutExtension(FileInfo file) => Path.GetFileNameWithoutExtension(file.Name);

    private async Task<ScanResult> SaveAsync(Dictionary<string, FoundGame> found)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var known = await db.Games.ToDictionaryAsync(g => g.Folder);
        // Without this, a drive that is not connected would hide all its games. Nobody has to have such a folder.
        if (folder.Gog is not null && !Directory.Exists(folder.Gog) && known.Values.Any(g => !g.IsMissing && GamesFolder.IsGog(g.Folder)))
            throw new DirectoryNotFoundException(folder.Gog);
        var now = time.GetUtcNow().UtcDateTime;
        int added = 0, missing = 0;

        foreach (var (key, entry) in found)
        {
            var (title, edition, year) = NamesFor(entry.Name);
            if (!known.TryGetValue(key, out var game))
            {
                game = new Game { Title = title, Edition = edition, Folder = key, AddedAt = now };
                db.Games.Add(game);
                added++;
            }
            // An earlier version of Archieve read the name differently. Otherwise the edition belongs to the admins.
            if (game.Title != title)
            {
                game.Title = title;
                game.Edition ??= edition;
            }
            game.Year = year ?? game.Year;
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

    /// <summary>"Gothic II [Gold Edition] (2003)" becomes the title "Gothic II", the edition "Gold Edition" and the year 2003.</summary>
    private static (string Title, string? Edition, int? Year) NamesFor(string folder)
    {
        var title = string.Join(' ', folder.Split(['_', ' '], StringSplitOptions.RemoveEmptyEntries));
        if (title.Length == 0)
            return (folder, null, null);

        var edition = TakeFromEnd(EditionAtEnd());
        var year = TakeFromEnd(YearAtEnd());
        // In front of a year, square brackets are always the edition, for example "[Remastered]".
        if (year is not null)
            edition ??= TakeFromEnd(EditionAtEnd()) ?? TakeFromEnd(SquareBracketsAtEnd());
        return (title, edition, year is null ? null : int.Parse(year));

        string? TakeFromEnd(Regex pattern)
        {
            if (pattern.Match(title) is not { Success: true } match)
                return null;
            title = match.Groups["rest"].Value;
            return match.Groups["taken"].Value.Trim();
        }
    }

    // Other brackets, such as a version, stay in the title.
    [GeneratedRegex(@"^(?<rest>.*\S) ?[(\[](?<taken>[^()\[\]]*\b(edition|goty)\b[^()\[\]]*)[)\]]$", RegexOptions.IgnoreCase)]
    private static partial Regex EditionAtEnd();

    [GeneratedRegex(@"^(?<rest>.*\S) ?\((?<taken>(19|20)[0-9]{2})\)$")]
    private static partial Regex YearAtEnd();

    [GeneratedRegex(@"^(?<rest>.*\S) ?\[(?<taken>[^\[\]]*[^\[\]\s][^\[\]]*)\]$")]
    private static partial Regex SquareBracketsAtEnd();
}
