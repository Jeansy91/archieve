namespace Archieve.Server.Library;

/// <summary>
/// Gives every game its details, because the genre filter needs them, and lets its description be written.
/// One game at a time with pauses: Steam allows about 200 requests in five minutes, and a game takes three.
/// </summary>
public class DetailsBackground(DetailsFetcher fetcher, WishList wishes, ILogger<DetailsBackground> logger)
    : BackgroundService
{
    private static readonly TimeSpan BetweenGames = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan WhenIdle = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var wait = BetweenGames;
        var cleaned = false;
        while (true)
        {
            await Task.Delay(wait, ct);
            try
            {
                if (!cleaned)
                {
                    await fetcher.RemoveWikipediaAsync(ct);
                    cleaned = true;
                }
                wait = await fetcher.FetchNextAsync(ct) ? BetweenGames : WhenIdle;
                await wishes.CheckAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "Fetching details failed.");
                wait = WhenIdle;
            }
        }
    }
}
