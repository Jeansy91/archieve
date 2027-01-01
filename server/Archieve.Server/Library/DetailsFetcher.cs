using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Looks up genre, description and pictures, when somebody opens a game's page for the first time and
/// otherwise slowly in the background, see <see cref="DetailsBackground"/>.
/// </summary>
public class DetailsFetcher(
    IServiceScopeFactory scopes, PictureStore store, TimeProvider time, ILogger<DetailsFetcher> logger)
{
    /// <summary>How long a source is left alone after a failure.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    // One game at a time. Two people opening the same page then cause one request, not two.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _pausedUntil = [];
    // So that a game which keeps failing does not hold up the others.
    private readonly HashSet<Guid> _triedInBackground = [];

    /// <summary>
    /// Looks up the next game without details. Waits while a source is paused: otherwise a short failure
    /// of Steam would give many games the second choice for good.
    /// </summary>
    /// <returns>False if there is nothing to do right now.</returns>
    public async Task<bool> FetchNextAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_pausedUntil.Values.Any(until => time.GetUtcNow() < until))
                return false;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var open = await db.Games.Where(g => !g.IsMissing && g.DetailsCheckedAt == null)
                .OrderBy(g => g.Title).Select(g => g.Id).ToListAsync(ct);
            var next = open.Where(id => !_triedInBackground.Contains(id)).Take(1).ToList();
            if (next.Count == 0)
            {
                _triedInBackground.Clear();
                return false;
            }
            _triedInBackground.Add(next[0]);
            await FetchLockedAsync(next[0], ct);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task FetchAsync(Guid id)
    {
        await _lock.WaitAsync();
        try
        {
            await FetchLockedAsync(id, CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task FetchLockedAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        if (await db.Games.FindAsync([id], ct) is not { IsMissing: false, DetailsCheckedAt: null } game)
            return;

        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IDetailsSource>())
        {
            if (_pausedUntil.TryGetValue(source.Name, out var until) && time.GetUtcNow() < until)
            {
                complete = false;
                continue;
            }
            try
            {
                if (await source.FindDetailsAsync(game.Title, ct) is not { } details)
                    continue;
                await ApplyAsync(game, details);
                complete = true;
                break;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(e, "{Source} did not answer properly.", source.Name);
                _pausedUntil[source.Name] = time.GetUtcNow() + Pause;
                complete = false;
            }
        }

        if (complete)
            game.DetailsCheckedAt = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    private async Task ApplyAsync(Game game, GameDetails details)
    {
        game.Description = details.Description;
        game.Genre = details.Genre;
        game.Developer = details.Developer;
        // The year in the folder name is meant for exactly this game, a search can find a remake.
        game.Year ??= details.Year;
        game.DetailsSource = details.Source;
        game.PictureCount = 0;
        foreach (var picture in details.Pictures)
            if (await store.SaveAsync(game.Id, picture, game.PictureCount))
                game.PictureCount++;
    }
}
