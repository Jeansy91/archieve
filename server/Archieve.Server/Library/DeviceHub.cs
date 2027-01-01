using System.Collections.Concurrent;

namespace Archieve.Server.Library;

/// <summary>
/// What is only worth knowing while the server runs: when each PC was last heard of, how far its installations
/// are, and whether its list of orders has changed.
/// </summary>
public class DeviceHub(TimeProvider time)
{
    public static readonly TimeSpan OnlineFor = TimeSpan.FromSeconds(45);

    /// <summary>How long a PC is left waiting for a change.</summary>
    public TimeSpan WaitTime { get; set; } = TimeSpan.FromSeconds(25);

    // Random, so that no revision of an earlier run of the server is mistaken for a current one.
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<Guid, State> _devices = new();
    private readonly ConcurrentDictionary<Guid, (long Done, long Total)> _progress = new();

    public void Contact(Guid device)
    {
        var state = StateOf(device);
        lock (state)
            state.Contact = time.GetUtcNow().UtcDateTime;
    }

    /// <param name="stored">What the database knows, which counts after a restart.</param>
    public DateTime LastSeen(Guid device, DateTime stored)
    {
        var state = StateOf(device);
        lock (state)
            return state.Contact > stored ? state.Contact.Value : stored;
    }

    public bool IsOnline(DateTime lastSeen) => time.GetUtcNow().UtcDateTime - lastSeen <= OnlineFor;

    public string Revision(Guid device)
    {
        var state = StateOf(device);
        lock (state)
            return RevisionOf(state);
    }

    /// <summary>Tells a waiting PC that its orders changed. Call it after the change is saved.</summary>
    public void Change(Guid device)
    {
        var state = StateOf(device);
        TaskCompletionSource changed;
        lock (state)
        {
            state.Revision++;
            changed = state.Changed;
            state.Changed = NewSignal();
        }
        changed.SetResult();
    }

    /// <summary>Returns once the revision is no longer <paramref name="seen"/>, at the latest after <see cref="WaitTime"/>.</summary>
    public async Task WaitAsync(Guid device, string seen, CancellationToken ct)
    {
        var state = StateOf(device);
        Task changed;
        // Comparing and taking the signal in one step, so no change gets lost in between.
        lock (state)
        {
            if (RevisionOf(state) != seen)
                return;
            changed = state.Changed.Task;
        }
        // Neither the timeout nor the cancellation is an error here.
        await changed.WaitAsync(WaitTime, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public (long Done, long Total) ProgressOf(Guid order) => _progress.GetValueOrDefault(order);

    public void Report(Guid order, long done, long total) => _progress[order] = (done, total);

    public void Forget(Guid order) => _progress.TryRemove(order, out _);

    private State StateOf(Guid device) => _devices.GetOrAdd(device, _ => new State());

    private string RevisionOf(State state) => $"{_run}-{state.Revision}";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class State
    {
        public long Revision;
        public DateTime? Contact;
        public TaskCompletionSource Changed = NewSignal();
    }
}
