using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>Fetches missing covers in the background, because hundreds of them take minutes.</summary>
public class CoverFetcher(
    IServiceScopeFactory scopes, DetailsFetcher details, GameMedia media, SteamLimit steamLimit,
    WishList wishes, ILogger<CoverFetcher> logger) : BackgroundService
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
                await TickOffAsync(ct);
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

    // Before IsBusy drops, so that whoever waited for a scan sees the fulfilled wishes too.
    private async Task TickOffAsync(CancellationToken ct)
    {
        try
        {
            await wishes.CheckAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError(e, "Checking the wish list failed.");
        }
    }

    private async Task<string?> WriteAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        var failed = 0;
        foreach (var game in await db.Games.Where(g => !g.IsMissing).OrderBy(g => g.Title).ToListAsync(ct))
        {
            if (!await media.UpdateAsync(db, game, ct: ct))
                failed++;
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
        var run = new CoverRun(DetailsFetcher.CoverSourcesOf(scope));

        var games = await db.Games
            .Where(g => !g.IsMissing
                && (g.ReloadRequested || (g.CoverSource == null || g.ReplacePictures) && g.CoverCheckedAt == null))
            .OrderBy(g => g.Title).Select(g => g.Id).ToListAsync(ct);
        foreach (var id in games)
        {
            await steamLimit.WaitForBackgroundAsync(ct);
            await details.CoverAsync(id, run, ct);
            if (run.Sources.Count == 0)
                break;
        }

        if (run.KeyRefused)
            return "SteamGridDB lehnt den Schlüssel ab. Prüfe ARCHIEVE_STEAMGRIDDB_KEY.";
        var silent = run.Silent.Union(run.Unmatched).ToList();
        return silent.Count == 0
            ? null
            : $"Keine richtige Antwort von {string.Join(" und ", silent)}. Lies den Ordner später noch einmal ein, um fehlende Cover zu laden.";
    }
}
