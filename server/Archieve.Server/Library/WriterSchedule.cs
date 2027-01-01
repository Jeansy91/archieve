namespace Archieve.Server.Library;

/// <summary>When the writer may work after failures. Everything starts over when the settings change.</summary>
public class WriterSchedule(AiSettings settings, TimeProvider time)
{
    /// <summary>How often one game is tried until the next start.</summary>
    public const int MaxAttempts = 3;

    private static readonly TimeSpan[] RateLimits =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), TimeSpan.FromHours(3)];
    private static readonly TimeSpan Unavailable = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Refused = TimeSpan.FromHours(6);

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, int> _attempts = [];
    private readonly Dictionary<Guid, string> _failures = [];
    private DateTimeOffset _pausedUntil;
    private string? _problem;
    private int _rateLimits, _rejections, _revision;

    public int Revision => settings.Revision;

    public DateTimeOffset? PausedUntil => Locked(() => time.GetUtcNow() < _pausedUntil ? _pausedUntil : (DateTimeOffset?)null);

    public string? Problem => Locked(() => _problem);

    public bool CanTry(Guid game) => Locked(() => _attempts.GetValueOrDefault(game) < MaxAttempts);

    /// <summary>What went wrong the last time with this game.</summary>
    public string? FailureOf(Guid game) => Locked(() => _failures.GetValueOrDefault(game));

    public void Forget(Guid game) => Locked(() =>
    {
        _failures.Remove(game);
        return _attempts.Remove(game);
    });

    /// <summary>Leaves a game alone until the next start.</summary>
    public void Skip(Guid game) => Locked(() =>
    {
        _failures[game] = "Die Quellen für diesen Text antworten gerade nicht.";
        return _attempts[game] = MaxAttempts;
    });

    /// <summary>The AI answered with a text for this game, so earlier problems are over.</summary>
    /// <param name="revision">Of the settings when the request was made. Old news change nothing.</param>
    public void Succeeded(Guid game, int revision) => Locked(() =>
    {
        if (revision == _revision)
        {
            (_problem, _rateLimits, _rejections) = (null, 0, 0);
            _failures.Remove(game);
        }
        return true;
    });

    public void Failed(Guid game, WriterException failure, int revision) => Locked(() =>
    {
        if (revision != _revision)
            return false;
        var now = time.GetUtcNow();
        switch (failure.Failure)
        {
            case WriterFailure.RateLimited:
                var wait = failure.RetryAfter is { } after && after > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Min(after.Ticks, TimeSpan.TicksPerDay))
                    : RateLimits[Math.Min(_rateLimits, RateLimits.Length - 1)];
                _rateLimits++;
                _pausedUntil = now + wait;
                _problem = failure.Message;
                break;
            case WriterFailure.Refused:
                (_pausedUntil, _problem) = (now + Refused, failure.Message);
                break;
            case WriterFailure.Unavailable:
                (_pausedUntil, _problem) = (now + Unavailable, failure.Message);
                break;
            case WriterFailure.Rejected:
                _attempts[game] = _attempts.GetValueOrDefault(game) + 1;
                _problem = _failures[game] = failure.Message;
                // Several in a row are not about the games.
                if (++_rejections >= MaxAttempts)
                    (_pausedUntil, _rejections) = (now + Refused, 0);
                break;
            default:
                _attempts[game] = _attempts.GetValueOrDefault(game) + 1;
                (_problem, _rateLimits, _rejections) = (null, 0, 0);
                _failures[game] = failure.Message;
                break;
        }
        return true;
    });

    private T Locked<T>(Func<T> action)
    {
        lock (_lock)
        {
            if (_revision != settings.Revision)
            {
                _revision = settings.Revision;
                _attempts.Clear();
                _failures.Clear();
                (_pausedUntil, _problem, _rateLimits, _rejections) = (default, null, 0, 0);
            }
            return action();
        }
    }
}
