namespace Archieve.Server.Auth;

/// <summary>
/// Stops guessing of time-based codes for one account from many addresses. Kept in memory only.
/// </summary>
public sealed class TwoFactorGuard(TimeProvider time)
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);

    private readonly Dictionary<Guid, (int Count, DateTimeOffset Until)> _attempts = [];

    /// <summary>
    /// Counts an attempt before the code is checked, so that parallel requests cannot get around the limit.
    /// </summary>
    /// <returns>False if the account has no attempt left.</returns>
    public bool TryTake(Guid user)
    {
        var now = time.GetUtcNow();
        lock (_attempts)
        {
            // Forgotten after a while, so the dictionary does not grow without bound.
            foreach (var old in _attempts.Where(a => a.Value.Until <= now).Select(a => a.Key).ToList())
                _attempts.Remove(old);
            var count = _attempts.GetValueOrDefault(user).Count;
            if (count >= MaxAttempts)
                return false;
            _attempts[user] = (count + 1, now + LockTime);
            return true;
        }
    }

    /// <summary>True if the last attempt has just been used up, or was before.</summary>
    public bool IsLocked(Guid user)
    {
        lock (_attempts)
            return _attempts.GetValueOrDefault(user).Count >= MaxAttempts;
    }

    public void Clear(Guid user)
    {
        lock (_attempts)
            _attempts.Remove(user);
    }
}
