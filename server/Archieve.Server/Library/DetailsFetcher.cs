using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Looks up genre, description and pictures, when somebody opens a game's page for the first time and
/// otherwise slowly in the background, see <see cref="DetailsBackground"/>.
/// </summary>
public class DetailsFetcher(
    IServiceScopeFactory scopes, PictureStore store, GameMedia media, TimeProvider time, ILogger<DetailsFetcher> logger)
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
            var open = await db.Games.Where(g => !g.IsMissing && (g.DetailsCheckedAt == null || g.ArtCheckedAt == null))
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
        if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
            return;
        var details = game.DetailsCheckedAt is null ? await FindDetailsAsync(scope, game.Title, ct) : new Answer<GameDetails>(null, true);
        // Needs to know which game it is at the shop, so the details come first.
        var art = details.IsComplete && game.ArtCheckedAt is null
            ? await FindArtAsync(scope, game, details.Found?.Source ?? game.DetailsSource, ct)
            : new Answer<Art>(null, false);

        // Searching takes a while. Whatever changed in the folder meanwhile is taken over first.
        await media.UpdateAsync(game, async () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (details.Found is { } found)
                await ApplyAsync(game, found);
            if (details.IsComplete)
                game.DetailsCheckedAt ??= now;
            if (game.BannerSource is null && art.Found?.Banner is { } banner && await store.SaveAsync(game.Id, banner.Content, PictureStore.Banner))
                game.BannerSource = banner.Source;
            if (game.LogoSource is null && art.Found?.Logo is { } logo && await store.SaveAsync(game.Id, logo.Content, PictureStore.Logo))
                game.LogoSource = logo.Source;
            if (art.IsComplete)
                game.ArtCheckedAt = now;
        }, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <param name="IsComplete">False if a source that could know more did not answer.</param>
    private record Answer<T>(T? Found, bool IsComplete);
    private record Art(Cover? Banner, Cover? Logo);

    private async Task<Answer<GameDetails>> FindDetailsAsync(AsyncServiceScope scope, string title, CancellationToken ct)
    {
        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IDetailsSource>())
        {
            var (found, answered) = await AskAsync(source.Name, source.Name, () => source.FindDetailsAsync(title, ct), ct);
            if (found is not null)
                return new(found, true);
            complete &= answered;
        }
        return new(null, complete);
    }

    private async Task<Answer<Art>> FindArtAsync(AsyncServiceScope scope, Game game, string? details, CancellationToken ct)
    {
        Cover? banner = null, logo = null;
        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IArtSource>().Where(s => s.IsConfigured))
        {
            // Not the pause of the details: missing pictures must not hold them up.
            var (_, answered) = await AskAsync<object>(source.Name, source.Name + " art", async () =>
            {
                if (game.BannerSource is null)
                    banner ??= await source.FindBannerAsync(game.Title, details, ct);
                if (game.LogoSource is null)
                    logo ??= await source.FindLogoAsync(game.Title, details, ct);
                return null;
            }, ct);
            complete &= answered;
            if ((banner is not null || game.BannerSource is not null) && (logo is not null || game.LogoSource is not null))
                return new(new Art(banner, logo), true);
        }
        return new(new Art(banner, logo), complete);
    }

    /// <summary>Leaves a source alone for a while after a failure.</summary>
    private async Task<(T? Found, bool Answered)> AskAsync<T>(string name, string pause, Func<Task<T?>> ask, CancellationToken ct)
        where T : class
    {
        if (_pausedUntil.TryGetValue(pause, out var until) && time.GetUtcNow() < until)
            return (null, false);
        try
        {
            return (await ask(), true);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "{Source} did not answer properly.", name);
            _pausedUntil[pause] = time.GetUtcNow() + Pause;
            return (null, false);
        }
    }

    private async Task ApplyAsync(Game game, GameDetails details)
    {
        game.Description = details.Description;
        // "game.nfo" may know these already, and the year in the folder name is meant for exactly this game, a search can find a remake.
        game.Genre ??= details.Genre;
        game.Developer ??= details.Developer;
        game.Year ??= details.Year;
        game.DetailsSource = details.Source;
        // Pictures in the game's folder are there on purpose.
        if (game.PicturesSource is not null)
            return;
        foreach (var picture in details.Pictures)
            if (await store.SaveAsync(game.Id, picture, $"{game.PictureCount}"))
                game.PictureCount++;
        if (game.PictureCount > 0)
            game.PicturesSource = details.Source;
    }
}
