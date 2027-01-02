using System.Collections.Concurrent;

namespace Archieve.Server.Library;

/// <summary>
/// What is only worth knowing while the server runs: when each PC was last heard of, how far its installations
/// are, and whether its list of orders has changed.
/// </summary>
public class DeviceHub(TimeProvider time)
{
    public static readonly TimeSpan OnlineFor = TimeSpan.FromSeconds(45);

    /// <summary>A PC that was silent for this long may be forgotten.</summary>
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(1);

    /// <summary>How long a PC is left waiting for a change.</summary>
    public TimeSpan WaitTime { get; set; } = TimeSpan.FromSeconds(25);

    // Random, so that no revision of an earlier run of the server is mistaken for a current one.
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<Guid, State> _devices = new();

    // One counter for all PCs, so that a forgotten and then new state never repeats a revision.
    private long _revisions;

    public void Contact(Guid device)
    {
        var state = StateOf(device);
        lock (state)
            state.Contact = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>When the PC was last heard of.</summary>
    /// <param name="stored">What the database knows, which counts after a restart.</param>
    public DateTime LastSeen(Guid device, DateTime stored)
    {
        if (!_devices.TryGetValue(device, out var state))
            return stored;
        lock (state)
            return state.Contact > stored ? state.Contact : stored;
    }

    public bool IsOnline(DateTime lastSeen) => time.GetUtcNow().UtcDateTime - lastSeen <= OnlineFor;

    public string Revision(Guid device)
    {
        // No state ever has the number 0.
        if (!_devices.TryGetValue(device, out var state))
            return RevisionOf(0);
        lock (state)
            return RevisionOf(state.Revision);
    }

    /// <summary>Tells a waiting PC that its orders changed. Call it after the change is saved.</summary>
    public void Change(Guid device)
    {
        // Without a state nobody waits, and a new one gets a revision of its own.
        if (_devices.TryGetValue(device, out var state))
            Change(state);
    }

    /// <summary>Forgets a PC and ends its waiting. Call it after the removal is saved.</summary>
    public void Remove(Guid device)
    {
        if (_devices.TryRemove(device, out var state))
            Change(state);
    }

    /// <summary>Forgets the PCs that have been silent for long, also those that went with their session.</summary>
    public void Prune()
    {
        var before = time.GetUtcNow().UtcDateTime - KeepFor;
        foreach (var (device, state) in _devices)
        {
            bool isSilent;
            lock (state)
                isSilent = state.Contact < before;
            if (isSilent)
                Remove(device);
        }
    }

    /// <summary>
    /// Returns once the revision is no longer <paramref name="seen"/> or the same PC asks again, at the latest
    /// after <see cref="WaitTime"/>.
    /// </summary>
    public async Task WaitAsync(Guid device, string seen, CancellationToken ct)
    {
        var state = StateOf(device);
        Task changed;
        // Comparing and taking the signal in one step, so no change gets lost in between.
        lock (state)
        {
            if (RevisionOf(state.Revision) != seen)
                return;
            // Only one request of a PC waits: this one ends the one before.
            state.Wake();
            changed = state.Changed.Task;
        }
        // Neither the timeout nor the cancellation is an error here.
        await changed.WaitAsync(WaitTime, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public (long Done, long Total) ProgressOf(Guid device, Guid order)
    {
        if (!_devices.TryGetValue(device, out var state))
            return default;
        lock (state)
            return state.Progress.GetValueOrDefault(order);
    }

    public void Report(Guid device, Guid order, long done, long total)
    {
        var state = StateOf(device);
        lock (state)
            state.Progress[order] = (done, total);
    }

    public void Forget(Guid device, Guid order)
    {
        if (!_devices.TryGetValue(device, out var state))
            return;
        lock (state)
            state.Progress.Remove(order);
    }

    private State StateOf(Guid device) => _devices.GetOrAdd(
        device, _ => new State { Revision = NextRevision(), Contact = time.GetUtcNow().UtcDateTime });

    private void Change(State state)
    {
        lock (state)
        {
            state.Revision = NextRevision();
            state.Wake();
        }
    }

    private long NextRevision() => Interlocked.Increment(ref _revisions);

    private string RevisionOf(long revision) => $"{_run}-{revision}";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class State
    {
        public long Revision;
        public DateTime Contact;
        public TaskCompletionSource Changed = NewSignal();
        public readonly Dictionary<Guid, (long Done, long Total)> Progress = [];

        public void Wake()
        {
            Changed.SetResult();
            Changed = NewSignal();
        }
    }
}
