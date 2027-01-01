namespace Archieve.Server.Library;

/// <summary>
/// Lets the writer work through the games, one at a time. Apart from <see cref="DetailsBackground"/>,
/// because writing can take many minutes.
/// </summary>
public class WriterBackground(DetailsFetcher fetcher, ILogger<WriterBackground> logger) : BackgroundService
{
    private static readonly TimeSpan BetweenGames = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan WhenIdle = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var wait = BetweenGames;
        while (true)
        {
            await Task.Delay(wait, ct);
            try
            {
                wait = await fetcher.WriteNextAsync(ct) ? BetweenGames : WhenIdle;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "Writing a description failed.");
                wait = WhenIdle;
            }
        }
    }
}
