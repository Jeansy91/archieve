using System.Text.Json;
using System.Text.Json.Serialization;

namespace Archieve.Server.Library;

/// <summary>A version that is, was or will be turned into an update or into another format.</summary>
/// <param name="Kind">"convert" to an update, or "format".</param>
/// <param name="State">"waiting", "running", "done", "failed" or "cancelled".</param>
/// <param name="Step">Null, "compare", "extract", "pack", "verify" or "downloads".</param>
/// <param name="Progress">Of the step, 0 to 1.</param>
/// <param name="Message">German, why it failed.</param>
public record StorageJob(
    Guid Id, Guid GameId, string Title, string Kind, string Current, string Target, string State, string? Step,
    double? Progress, long Size, long? NewSize, string? Message)
{
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>How often the server ended while this job ran, without being stopped.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Interrupted { get; init; }

    public bool IsFinished => State is Done or Failed or Cancelled;
}

/// <summary>
/// The queue of conversions. Waiting and running ones are kept in "storage-jobs.json" in the data folder and start
/// again from the beginning after a restart. One that the server did not survive twice fails.
/// </summary>
public class StorageJobs
{
    private const int MaxListed = 200;
    private const int MaxInterrupted = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly ILogger<StorageJobs> _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _signal = new(0);
    // In the order in which they run, finished ones stay where they were.
    private readonly List<StorageJob> _jobs = [];
    private (Guid Id, CancellationTokenSource Cancel)? _running;

    public StorageJobs(string file, ILogger<StorageJobs> logger)
    {
        (_file, _logger) = (file, logger);
        try
        {
            if (!File.Exists(file))
                return;
            _jobs.AddRange((JsonSerializer.Deserialize<List<StorageJob>>(File.ReadAllText(file), Json) ?? [])
                    .Where(j => j is { Current: not null, Target: not null, Title: not null })
                    .Select(Loaded));
            // At once, so that no interruption is counted twice.
            Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogError(e, "{File} cannot be read. The conversions in it are not run.", file);
        }
    }

    // What is stored as running was cut off: by a crash, or because it needed too much memory.
    private static StorageJob Loaded(StorageJob job)
    {
        var interrupted = job.Interrupted + (job.State == StorageJob.Running ? 1 : 0);
        var isGivenUp = interrupted >= MaxInterrupted;
        return job with
        {
            State = isGivenUp ? StorageJob.Failed : StorageJob.Waiting, Step = null, Progress = null,
            Message = isGivenUp
                ? "Der Server wurde während dieses Auftrags zweimal beendet. Versuche es noch einmal, wenn genug Arbeitsspeicher frei ist."
                : null,
            Interrupted = interrupted,
        };
    }

    public List<StorageJob> Snapshot()
    {
        lock (_lock)
            return [.. _jobs];
    }

    public bool IsRunning(Guid game)
    {
        lock (_lock)
            return _jobs.Any(j => j.GameId == game && j.State == StorageJob.Running);
    }

    /// <summary>Appends jobs, except those that wait or run already.</summary>
    /// <param name="ageOf">Larger for an older version. Of one game, the oldest runs first.</param>
    public void Add(IEnumerable<StorageJob> jobs, Func<StorageJob, int> ageOf)
    {
        lock (_lock)
        {
            var added = new HashSet<Guid>();
            // Checked one after the other, so that the same version is not added twice.
            foreach (var job in jobs.Where(job => !_jobs.Any(j => !j.IsFinished && j.GameId == job.GameId && j.Current == job.Current)))
            {
                _jobs.Add(job);
                added.Add(job.GameId);
            }
            foreach (var game in added)
            {
                var places = Enumerable.Range(0, _jobs.Count)
                    .Where(i => _jobs[i].GameId == game && _jobs[i].State == StorageJob.Waiting).ToList();
                var ordered = places.Select(i => _jobs[i]).OrderByDescending(ageOf).ToList();
                for (var i = 0; i < places.Count; i++)
                    _jobs[places[i]] = ordered[i];
            }
            Save();
        }
        _signal.Release();
    }

    /// <summary>Waits until there is a job and marks it as running.</summary>
    /// <param name="cancel">Cancelled when an admin cancels the job.</param>
    public async Task<StorageJob> TakeAsync(CancellationTokenSource cancel, CancellationToken ct)
    {
        while (true)
        {
            lock (_lock)
            {
                var index = _jobs.FindIndex(j => j.State == StorageJob.Waiting);
                if (index >= 0)
                {
                    _running = (_jobs[index].Id, cancel);
                    _jobs[index] = _jobs[index] with { State = StorageJob.Running };
                    Save();
                    return _jobs[index];
                }
            }
            await _signal.WaitAsync(ct);
        }
    }

    public void Progress(Guid id, string step, double? progress) =>
        Change(id, j => j with { Step = step, Progress = progress }, save: false);

    /// <summary>Puts the running job back, because the server stops.</summary>
    public void Requeue(Guid id)
    {
        lock (_lock)
        {
            _running = null;
            Change(id, j => j with { State = StorageJob.Waiting, Step = null, Progress = null }, save: true);
        }
    }

    public void Finish(Guid id, string state, string? message = null, long? newSize = null)
    {
        lock (_lock)
        {
            _running = null;
            Change(id, j => j with { State = state, Step = null, Progress = null, Message = message, NewSize = newSize }, save: false);
            var surplus = _jobs.Count - MaxListed;
            foreach (var old in _jobs.Where(j => j.IsFinished).Take(Math.Max(0, surplus)).ToList())
                _jobs.Remove(old);
            Save();
        }
    }

    /// <summary>Takes a waiting job out of the queue and tells a running one to stop.</summary>
    /// <returns>False if there is no such job. A finished one stays as it is.</returns>
    public bool Cancel(Guid id)
    {
        CancellationTokenSource? running = null;
        lock (_lock)
        {
            if (_jobs.Find(j => j.Id == id) is not { } job)
                return false;
            if (job.State == StorageJob.Waiting)
            {
                Change(id, j => j with { State = StorageJob.Cancelled }, save: false);
                Save();
            }
            else if (_running?.Id == id)
                running = _running.Value.Cancel;
        }
        // Outside the lock, because whatever waits for the token runs right away.
        try
        {
            running?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            _logger.LogDebug("The job {Id} had just ended when it was cancelled.", id);
        }
        return true;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _jobs.RemoveAll(j => j.IsFinished);
            Save();
        }
    }

    private void Change(Guid id, Func<StorageJob, StorageJob> change, bool save)
    {
        lock (_lock)
        {
            var index = _jobs.FindIndex(j => j.Id == id);
            if (index >= 0)
                _jobs[index] = change(_jobs[index]);
            if (save)
                Save();
        }
    }

    private void Save()
    {
        try
        {
            // Written next to the target first, so that a crash never leaves half a file.
            var draft = _file + ".tmp";
            File.WriteAllText(draft, JsonSerializer.Serialize(_jobs.Where(j => !j.IsFinished), Json));
            File.Move(draft, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(e, "{File} cannot be written.", _file);
        }
    }
}
