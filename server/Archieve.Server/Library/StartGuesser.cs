using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>Wakes <see cref="StartGuesser"/>. Apart from it, so that whoever changes games does not depend on it.</summary>
public class StartGuessSignal
{
    private readonly SemaphoreSlim _signal = new(0);

    public void Wake()
    {
        if (_signal.CurrentCount == 0)
            _signal.Release();
    }

    public Task WaitAsync(CancellationToken ct) => _signal.WaitAsync(ct);
}

/// <summary>
/// Looks for the program to start of every game that has none yet, one game at a time. Works at the start and
/// whenever it is woken. It only writes its own columns, so that nothing changed meanwhile is undone, and never
/// "game.nfo": a guess releases nothing.
/// </summary>
public class StartGuesser(
    StartGuessSignal signal, GamePackages packages, StartCandidates candidates, WishList wishes, IServiceScopeFactory scopes,
    ILogger<StartGuesser> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                // A database from before knows nothing about the packages yet. That is quick to find out.
                if (await ForEachGameAsync(FillAsync, ct))
                    await wishes.CheckAsync(ct);
                await ForEachGameAsync(GuessAsync, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "Looking for start files failed.");
            }
            await signal.WaitAsync(ct);
        }
    }

    /// <summary>A game that cannot be read is tried again the next time.</summary>
    private async Task<bool> ForEachGameAsync(
        Func<ArchieveDb, Game, CancellationToken, Task<bool>> work, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var changed = false;
        foreach (var id in await db.Games.Where(g => !g.IsMissing).OrderBy(g => g.Title).Select(g => g.Id).ToListAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            // Read right before the work, because the games before may have taken long.
            if (await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing, ct) is not { } game)
                continue;
            try
            {
                changed |= await work(db, game, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "The folder of {Game} cannot be read.", game.Title);
            }
        }
        return changed;
    }

    private async Task<bool> FillAsync(ArchieveDb db, Game game, CancellationToken ct)
    {
        if (game.PackagesKey is not null)
            return false;
        GamePackages.Remember(game, packages.PackagesOf(game.Folder));
        var (offered, hidden, key) = (game.Offered, game.HasHidden, game.PackagesKey);
        return await db.Games.Where(g => g.Id == game.Id && g.Folder == game.Folder && g.PackagesKey == null).ExecuteUpdateAsync(s => s
            .SetProperty(g => g.Offered, offered)
            .SetProperty(g => g.HasHidden, hidden)
            .SetProperty(g => g.PackagesKey, key), ct) > 0;
    }

    private async Task<bool> GuessAsync(ArchieveDb db, Game game, CancellationToken ct)
    {
        if (game.StartGuessState is not null || game.Offered.FirstOrDefault()?.System is not { } system
            || game.StartEntries.Any(e => e.System == system))
            return false;
        var found = candidates.Find(game, system);
        var guess = found.IsComplete ? StartCandidates.Obvious(found.Files, game.Title) : null;
        var state = !found.IsComplete ? "unreadable"
            : guess is not null ? "clear"
            : found.Files.Any(f => !f.IsHelper) ? "several"
            : "none";
        var key = game.PackagesKey;
        // Not for packages that changed while they were looked into, or for a folder that was renamed meanwhile.
        return await db.Games.Where(g => g.Id == game.Id && g.Folder == game.Folder && g.PackagesKey == key).ExecuteUpdateAsync(s => s
            .SetProperty(g => g.StartGuess, guess)
            .SetProperty(g => g.StartGuessState, state), ct) > 0;
    }
}
