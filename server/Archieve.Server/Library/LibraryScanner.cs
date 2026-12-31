using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

public record GamesFolder(string Path);

public record ScanResult(int Added, int Missing, int Total);

/// <summary>Brings the database in line with the games folder.</summary>
public class LibraryScanner(GamesFolder folder, IServiceScopeFactory scopes, TimeProvider time)
{
    // Folders that a NAS or an operating system puts next to the games.
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "#recycle", "#snapshot", "$RECYCLE.BIN", "System Volume Information", "lost+found",
    };

    // Links inside a game are not followed: they could lead in circles.
    private static readonly EnumerationOptions AllFiles = new()
    {
        RecurseSubdirectories = true,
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
            return await SaveAsync(await Task.Run(ReadFolder));
        }
        finally
        {
            _lock.Release();
        }
    }

    private Dictionary<string, long> ReadFolder() =>
        new DirectoryInfo(folder.Path).EnumerateDirectories()
            .Where(d => !d.Name.StartsWith('.') && !SystemFolders.Contains(d.Name))
            .ToDictionary(d => d.Name, d => d.EnumerateFiles("*", AllFiles).Sum(f => f.Length));

    private async Task<ScanResult> SaveAsync(Dictionary<string, long> found)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var known = await db.Games.ToDictionaryAsync(g => g.Folder);
        var now = time.GetUtcNow().UtcDateTime;
        int added = 0, missing = 0;

        foreach (var (name, size) in found)
        {
            if (!known.TryGetValue(name, out var game))
            {
                db.Games.Add(new Game { Title = TitleFor(name), Folder = name, Size = size, AddedAt = now });
                added++;
                continue;
            }
            if (game.IsMissing)
                added++;
            game.IsMissing = false;
            game.Size = size;
        }

        foreach (var game in known.Values.Where(g => !g.IsMissing && !found.ContainsKey(g.Folder)))
        {
            game.IsMissing = true;
            missing++;
        }

        await db.SaveChangesAsync();
        return new ScanResult(added, missing, found.Count);
    }

    private static string TitleFor(string folder)
    {
        var title = string.Join(' ', folder.Split(['_', ' '], StringSplitOptions.RemoveEmptyEntries));
        return title.Length > 0 ? title : folder;
    }
}
