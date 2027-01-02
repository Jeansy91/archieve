using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Archieve.Server.Library;

/// <summary>The entry online that a game belongs to, and what the game is called.</summary>
/// <param name="Source">See <see cref="Data.Game.DetailsSource"/>. Null if there is none.</param>
/// <param name="Name">What the entry is called, if known.</param>
public record Entry(string Title, string? Source, string? Name)
{
    public long? SteamId => StoreText.IdIn(Source, "steam");
    public string? GogId => StoreText.IdIn(Source, "gog")?.ToString();
    public long? IgdbId => StoreText.IdIn(Source, "igdb");

    public static Entry Of(Data.Game game) => new(game.Title, game.DetailsSource, game.MatchName);
}

/// <summary>Holds back requests to a website that only allows so many in a while. Whoever comes after waits.</summary>
/// <remarks>
/// The background keeps a reserve free, so that a page or a choice of an admin does not have to wait. It asks before
/// each game, which may take more requests than are left above the reserve. Those then wait like any other.
/// </remarks>
public abstract class RequestLimit(int permits, TimeSpan window, int reserve) : IDisposable
{
    private readonly SlidingWindowRateLimiter _limiter = new(new SlidingWindowRateLimiterOptions
    {
        PermitLimit = permits, Window = window, SegmentsPerWindow = 10, QueueLimit = int.MaxValue,
    });

    /// <summary>For every request, right before it.</summary>
    public async Task WaitAsync(CancellationToken ct) => (await _limiter.AcquireAsync(1, ct)).Dispose();

    /// <summary>For work that nobody waits for, before it takes any lock.</summary>
    public async Task WaitForBackgroundAsync(CancellationToken ct)
    {
        var pause = TimeSpan.FromTicks(Math.Max(window.Ticks / 300, TimeSpan.FromMilliseconds(10).Ticks));
        while (_limiter.GetStatistics()!.CurrentAvailablePermits <= reserve)
            await Task.Delay(pause, ct);
    }

    public void Dispose() => _limiter.Dispose();
}

/// <summary>Steam allows about 200 requests to its shop in five minutes.</summary>
public sealed class SteamLimit(int permits, TimeSpan window, int reserve) : RequestLimit(permits, window, reserve)
{
    public SteamLimit() : this(180, TimeSpan.FromMinutes(5), 50)
    {
    }
}

/// <summary>Wikidata and Wikipedia refuse programs that ask too often. One limit for both.</summary>
public sealed class WikimediaLimit(int permits, TimeSpan window, int reserve) : RequestLimit(permits, window, reserve)
{
    // Measured: with a contact address in the User-Agent, 90 requests in two minutes were fine. Without one, Wikidata
    // refused after about 10 in a minute. A game usually takes several, hence the large reserve.
    private const int Permits = 30;
    private const int Reserve = 12;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public WikimediaLimit() : this(Permits, Window, Reserve)
    {
    }
}

/// <summary>A website refused a request and said when to ask again.</summary>
public sealed class RetryLaterException(HttpStatusCode status, TimeSpan retryAfter)
    : HttpRequestException($"Response status code does not indicate success: {(int)status}.", null, status)
{
    public TimeSpan RetryAfter => retryAfter;
}

/// <summary>Leaves a website alone for a while after a failure.</summary>
/// <remarks>
/// If the website says how long to wait, the first failure in a row pauses only that long. Further ones pause at
/// least <see cref="Length"/>.
/// </remarks>
public class SourcePauses(TimeProvider time, ILogger<SourcePauses> logger)
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(5);
    // Bounds for what a website asks for.
    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Longest = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = [];
    private readonly ConcurrentDictionary<string, int> _failures = [];

    public bool IsPaused(string name) => _until.TryGetValue(name, out var until) && time.GetUtcNow() < until;

    public void Clear() => _until.Clear();

    /// <summary>Ends the pauses of one website, those for texts and pictures too.</summary>
    public void Forget(string source)
    {
        foreach (var name in _until.Keys.Concat(_failures.Keys).Where(n => n == source || n.StartsWith(source + " ", StringComparison.Ordinal)))
        {
            _until.TryRemove(name, out _);
            _failures.TryRemove(name, out _);
        }
    }

    public IEnumerable<string> Paused => _until.Keys.Where(IsPaused);

    /// <summary>How often it failed since it last answered.</summary>
    public int Failures(string name) => _failures.GetValueOrDefault(name);

    public async Task<(T? Found, bool Answered)> AskAsync<T>(string name, Func<Task<T?>> ask, CancellationToken ct)
        where T : class
    {
        if (IsPaused(name))
            return (null, false);
        try
        {
            var found = await ask();
            _failures.TryRemove(name, out _);
            return (found, true);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or TimeoutException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "{Source} did not answer properly.", name);
            var failures = _failures.AddOrUpdate(name, 1, (_, count) => count + 1);
            _until[name] = time.GetUtcNow() + PauseAfter(e, failures);
            return (null, false);
        }
    }

    private static TimeSpan PauseAfter(Exception failure, int inARow)
    {
        if (failure is not RetryLaterException { RetryAfter: var asked })
            return Length;
        var pause = TimeSpan.FromTicks(Math.Clamp(asked.Ticks, Shortest.Ticks, Longest.Ticks));
        return inARow > 1 && pause < Length ? Length : pause;
    }
}
