namespace Archieve.Server.Library;

/// <summary>Knows which packages are being downloaded, so that none is moved away meanwhile.</summary>
public class DownloadTracker(TimeProvider time)
{
    // A client asks for the parts of a file one by one, with pauses in between.
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly Dictionary<(Guid, string), (int Open, DateTimeOffset Last)> _downloads = [];

    /// <summary>Notes a request for a file of a package, until the result is disposed.</summary>
    public IDisposable Begin(Guid game, string package)
    {
        var key = (game, package.ToUpperInvariant());
        Count(key, 1);
        return new Lease(() => Count(key, -1));
    }

    public bool IsIdle(Guid game, string package)
    {
        lock (_lock)
            return !_downloads.TryGetValue((game, package.ToUpperInvariant()), out var known)
                || known.Open == 0 && time.GetUtcNow() - known.Last >= Quiet;
    }

    private void Count((Guid, string) key, int change)
    {
        lock (_lock)
            _downloads[key] = (_downloads.GetValueOrDefault(key).Open + change, time.GetUtcNow());
    }

    private sealed class Lease(Action end) : IDisposable
    {
        private Action? _end = end;

        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
    }
}
