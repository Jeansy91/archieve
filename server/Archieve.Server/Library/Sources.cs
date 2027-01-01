using System.Collections.Concurrent;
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

    public static Entry Of(Data.Game game) => new(game.Title, game.DetailsSource, game.MatchName);
}

/// <summary>Steam allows about 200 requests to its shop in five minutes. Whoever comes after waits.</summary>
/// <remarks>
/// The background keeps a reserve free, so that a page or a choice of an admin does not have to wait. It asks before
/// each game, which may take a few requests more than are left above the reserve.
/// </remarks>
public sealed class SteamLimit(int permits, TimeSpan window, int reserve) : IDisposable
{
    private readonly SlidingWindowRateLimiter _limiter = new(new SlidingWindowRateLimiterOptions
    {
        PermitLimit = permits, Window = window, SegmentsPerWindow = 10, QueueLimit = int.MaxValue,
    });

    public SteamLimit() : this(180, TimeSpan.FromMinutes(5), 50)
    {
    }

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

/// <summary>Leaves a website alone for a while after a failure.</summary>
public class SourcePauses(TimeProvider time, ILogger<SourcePauses> logger)
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = [];
    private readonly ConcurrentDictionary<string, int> _failures = [];

    public bool IsPaused(string name) => _until.TryGetValue(name, out var until) && time.GetUtcNow() < until;

    public void Clear() => _until.Clear();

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
            _until[name] = time.GetUtcNow() + Length;
            _failures.AddOrUpdate(name, 1, (_, count) => count + 1);
            return (null, false);
        }
    }
}
