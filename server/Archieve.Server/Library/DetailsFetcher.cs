using System.Text.Json;
using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>
/// Looks up description and pictures when somebody opens a game's page for the first time. Doing it for
/// the whole library at once would run into Steam's limit.
/// </summary>
public class DetailsFetcher(
    IServiceScopeFactory scopes, PictureStore store, TimeProvider time, ILogger<DetailsFetcher> logger)
{
    /// <summary>How long a source is left alone after a failure.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    // One game at a time. Two people opening the same page then cause one request, not two.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _pausedUntil = [];

    public async Task FetchAsync(Guid id)
    {
        await _lock.WaitAsync();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync(id) is not { IsMissing: false, DetailsCheckedAt: null } game)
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
                    if (await source.FindDetailsAsync(game.Title, CancellationToken.None) is not { } details)
                        continue;
                    await ApplyAsync(game, details);
                    complete = true;
                    break;
                }
                catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException)
                {
                    logger.LogWarning(e, "{Source} did not answer properly.", source.Name);
                    _pausedUntil[source.Name] = time.GetUtcNow() + Pause;
                    complete = false;
                }
            }

            if (complete)
                game.DetailsCheckedAt = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ApplyAsync(Game game, GameDetails details)
    {
        game.Description = details.Description;
        game.Genre = details.Genre;
        game.Developer = details.Developer;
        game.Year = details.Year;
        game.DetailsSource = details.Source;
        game.PictureCount = 0;
        foreach (var picture in details.Pictures)
            if (await store.SaveAsync(game.Id, picture, game.PictureCount))
                game.PictureCount++;
    }
}
