using System.Net;
using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>Fetches missing covers in the background, because hundreds of them take minutes.</summary>
public class CoverFetcher(
    IServiceScopeFactory scopes, PictureStore covers, GameMedia media, TimeProvider time, ILogger<CoverFetcher> logger) : BackgroundService
{
    private readonly SemaphoreSlim _requests = new(0);
    private int _open;

    public bool IsBusy => Volatile.Read(ref _open) > 0;

    /// <summary>What an admin should know about the last run.</summary>
    public string? Problem { get; private set; }

    public void Start()
    {
        Interlocked.Increment(ref _open);
        _requests.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Picks up what a restart interrupted.
        Start();
        while (true)
        {
            await _requests.WaitAsync(ct);
            try
            {
                var fetching = await FetchAsync(ct);
                // Last, so that new covers are written too. After that, every folder is complete.
                var writing = await WriteAsync(ct);
                Problem = fetching is null ? writing : $"{fetching} {writing}".Trim();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "Fetching covers failed.");
                Problem = "Die Cover konnten nicht geladen werden. Mehr dazu steht im Protokoll des Servers.";
            }
            finally
            {
                Interlocked.Decrement(ref _open);
            }
        }
    }

    private async Task<string?> WriteAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var failed = 0;
        foreach (var game in await db.Games.Where(g => !g.IsMissing).OrderBy(g => g.Title).ToListAsync(ct))
        {
            if (!await media.UpdateAsync(game, ct: ct))
                failed++;
            await db.SaveChangesAsync(ct);
        }
        return failed switch
        {
            0 => null,
            1 => "In einem Spielordner kann Archieve Bilder und Angaben nicht speichern. Prüfe, ob es dort schreiben darf.",
            _ => $"In {failed} Spielordnern kann Archieve Bilder und Angaben nicht speichern. Prüfe, ob es dort schreiben darf.",
        };
    }

    private async Task<string?> FetchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var sources = scope.ServiceProvider.GetServices<ICoverSource>().Where(s => s.IsConfigured).ToList();
        var silent = new List<string>();
        var keyRefused = false;

        var games = await db.Games.Where(g => !g.IsMissing && g.CoverSource == null && g.CoverCheckedAt == null)
            .OrderBy(g => g.Title).ToListAsync(ct);
        foreach (var game in games)
        {
            foreach (var source in sources.ToList())
            {
                try
                {
                    if (await source.FindAsync(game.Title, ct) is { } cover && await covers.SaveAsync(game.Id, cover.Content))
                    {
                        game.CoverSource = cover.Source;
                        break;
                    }
                }
                catch (Exception e) when (e is HttpRequestException or JsonException
                    || (e is TaskCanceledException && !ct.IsCancellationRequested))
                {
                    // Left alone for the rest of this run. The other sources go on.
                    logger.LogWarning(e, "{Source} did not answer properly.", source.Name);
                    sources.Remove(source);
                    if (source is SteamGridDb
                        && e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                        keyRefused = true;
                    else
                        silent.Add(source.Name);
                }
            }

            // A game that not every source was asked about stays open for the next run.
            if (silent.Count == 0 && !keyRefused)
                game.CoverCheckedAt = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            if (sources.Count == 0)
                break;
        }

        if (keyRefused)
            return "SteamGridDB lehnt den Schlüssel ab. Prüfe ARCHIEVE_STEAMGRIDDB_KEY.";
        return silent.Count == 0
            ? null
            : $"Keine richtige Antwort von {string.Join(" und ", silent)}. Lies den Ordner später noch einmal ein, um fehlende Cover zu laden.";
    }
}
