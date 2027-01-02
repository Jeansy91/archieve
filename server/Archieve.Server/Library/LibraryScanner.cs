using System.Text.RegularExpressions;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>A game as a scan finds it in a games folder.</summary>
/// <param name="Name">The title and perhaps the edition, still as the folder or file spells them.</param>
/// <param name="Media">What lies next to the game itself.</param>
/// <param name="IsGog">See <see cref="GogCheck"/>.</param>
/// <param name="Packages">Null if they cannot be read for the moment.</param>
public record FoundGame(string Name, long Size, MediaFiles Media, bool IsGog, List<GamePackage>? Packages = null);

public record ScanResult(int Added, int Missing, int Total);

/// <summary>Brings the database in line with the games folders.</summary>
public partial class LibraryScanner(
    GamesFolder folder, GameMedia media, GamePackages packages, CoverFetcher fetcher, StartGuessSignal guesses,
    SourcePauses pauses, StorageCheck storage, IServiceScopeFactory scopes, TimeProvider time, ILogger<LibraryScanner> logger)
{
    // Folders that a NAS or an operating system puts next to the games.
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "#recycle", "#snapshot", "$RECYCLE.BIN", "System Volume Information", "lost+found",
    };

    private static readonly string[] ArchiveExtensions = [".zip", ".7z"];

    private static readonly EnumerationOptions OwnFiles = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>When a scan last finished, null if none did since the server started.</summary>
    public DateTime? LastScan { get; private set; }

    /// <summary>Keeps scans out until disposed, for whoever renames in the games folders. Null if one is running.</summary>
    public IDisposable? Hold() => _lock.Wait(0) ? new Held(_lock) : null;

    private sealed class Held(SemaphoreSlim scans) : IDisposable
    {
        public void Dispose() => scans.Release();
    }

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
            LastScan = time.GetUtcNow().UtcDateTime;
            guesses.Wake();
            storage.Again();
            // Scanning by hand also means: ask again.
            pauses.Clear();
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
        return folder.All()
            .SelectMany(root => ReadFolder(root.Path).Select(game => (Key: root.Prefix + game.Key, game.Value)))
            .ToDictionary(game => game.Key, game => game.Value with { Packages = ReadPackages(game.Key) });
    }

    private List<GamePackage>? ReadPackages(string key)
    {
        try
        {
            return packages.PackagesOf(key);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A drive that stutters must not empty the library.
            logger.LogWarning(e, "The versions in {Folder} cannot be read.", key);
            return null;
        }
    }

    private static Dictionary<string, FoundGame> ReadFolder(string path)
    {
        var root = new DirectoryInfo(path);
        var found = root.EnumerateDirectories()
            .Where(d => !IsHidden(d.Name) && !SystemFolders.Contains(d.Name))
            .ToDictionary(d => d.Name, d =>
            {
                var content = d.EnumerateFiles("*", GameFiles.Everything).ToList();
                var media = GameMedia.Find(d);
                return new FoundGame(
                    d.Name,
                    content.Sum(f => f.Length) - media.Size,
                    media,
                    GogCheck.IsGog(content));
            });

        var neighbours = GameMedia.Neighbours(root);
        foreach (var archive in root.EnumerateFiles("*", OwnFiles)
            .Where(f => !IsHidden(f.Name) && ArchiveExtensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase)))
        {
            found.Add(archive.Name, new FoundGame(
                NameOf(archive.Name, isArchive: true), archive.Length, GameMedia.Find(archive, neighbours), GogCheck.IsGog([archive])));
        }
        return found;
    }

    // "_Redistributables" and the like belong to the games but are none.
    private static bool IsHidden(string name) => name[0] is '.' or '_';

    private static string NameOf(string entry, bool isArchive) => isArchive ? Path.GetFileNameWithoutExtension(entry) : entry;

    private async Task<ScanResult> SaveAsync(Dictionary<string, FoundGame> found)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var known = await db.Games.ToDictionaryAsync(g => g.Folder);
        var byId = known.Values.ToDictionary(g => g.Id);
        var now = time.GetUtcNow().UtcDateTime;
        int added = 0, missing = 0;

        foreach (var (key, entry) in found)
        {
            var (title, edition, year) = NamesFor(entry.Name);
            if (!known.TryGetValue(key, out var game))
            {
                var nfo = ReadNfo(entry.Media.Nfo);
                var id = nfo?.Id;
                if (id is not null && byId.TryGetValue(id.Value, out var renamed))
                {
                    // Somebody renamed the folder, or copied it. A copy becomes a game of its own.
                    if (!found.ContainsKey(renamed.Folder))
                        game = Rename(renamed, key, entry.Name);
                    else
                        id = null;
                }
                if (game is null)
                {
                    game = new Game
                    {
                        Id = id ?? Guid.CreateVersion7(), Title = title, Edition = edition, Folder = key, AddedAt = nfo?.AddedAt ?? now,
                    };
                    db.Games.Add(game);
                    byId.Add(game.Id, game);
                    added++;
                }
            }
            // An earlier version of Archieve read the name differently. Otherwise the title belongs to
            // "game.nfo" and the edition to the admins.
            if (game.NfoVersion is null && game.Title != title)
            {
                game.Title = title;
                game.Edition ??= edition;
            }
            if (game.NfoVersion is null)
                game.Year = year ?? game.Year;
            if (game.IsMissing)
                added++;
            game.IsMissing = false;
            game.Size = entry.Size;
            game.IsGog = entry.IsGog;
            await media.TakeOverAsync(game, entry.Media);
            // After "game.nfo", which says what is hidden.
            if (entry.Packages is { } read)
                GameMedia.Remember(db, game, read);
            // The drive may only have stuttered.
            if (game.StartGuessState == "unreadable")
                game.StartGuessState = null;
            // Scanning by hand is also the way to look again for what was not found before.
            // What an admin said is never undone by itself.
            if (game is { MatchState: "unsure", DetailsSource: null })
                game.MatchState = null;
            if (game.MatchState == "none")
                continue;
            if (game.DetailsSource is null)
                game.DetailsCheckedAt = null;
            if (game.DetailsSource is null && game.DescriptionSources is null)
                (game.TextsCheckedAt, game.WriterCheckedAt) = (null, null);
            if (game.CoverSource is null)
                game.CoverCheckedAt = null;
            if (game.BannerSource is null || game.LogoSource is null)
                game.ArtCheckedAt = null;
        }

        foreach (var game in byId.Values.Where(g => !g.IsMissing && !found.ContainsKey(g.Folder)))
        {
            game.IsMissing = true;
            missing++;
        }

        await db.SaveChangesAsync();
        return new ScanResult(added, missing, found.Count);
    }

    private static Game Rename(Game game, string key, string name)
    {
        // A name that spells what the game already is says nothing new, even where reading it would: without a
        // year, "Title [Remastered]" would become the title.
        if (StorageNames.FolderName(StorageSettings.Defaults.FolderPattern!, game.Title, game.Edition, game.Year) is { } spelled
            && StorageNames.Compose(spelled) == StorageNames.Compose(name))
        {
            game.Folder = key;
            return game;
        }
        var old = game.Folder[(game.Folder.LastIndexOf('/') + 1)..];
        var isArchive = ArchiveExtensions.Contains(Path.GetExtension(old), StringComparer.OrdinalIgnoreCase);
        var (before, after) = (NamesFor(NameOf(old, isArchive)), NamesFor(name));
        // What came from the old name follows the new one. What somebody chose stays.
        if (game.Title == before.Title)
            game.Title = after.Title;
        if (game.Edition == before.Edition)
            game.Edition = after.Edition;
        if (game.Year == before.Year)
            game.Year = after.Year;
        // Another name may mean another game.
        if ((before.Title != after.Title || before.Year != after.Year) && game.MatchState is "sure" or "unsure")
            game.MatchState = null;
        game.Folder = key;
        return game;
    }

    private static GameNfo? ReadNfo(FileInfo? file)
    {
        try
        {
            return file is null ? null : GameNfo.Read(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The year in the name of a game's folder or archive, or null.</summary>
    public static int? YearInName(string key)
    {
        var name = key[(key.LastIndexOf('/') + 1)..];
        return NamesFor(NameOf(name, ArchiveExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))).Year;
    }

    /// <summary>The title in the name of a game's folder.</summary>
    public static string TitleInName(string key) => NamesFor(key[(key.LastIndexOf('/') + 1)..]).Title;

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
