namespace Capataz.Core.Jobs;

/// <summary>What a person asked for when they had a running subtask run again.</summary>
public sealed record SubtaskRetry(string? Worker, string? Model, string? Effort, bool FromScratch);

/// <summary>The attempt of every subtask that is running right now, and the retry asked of it.</summary>
public sealed class SubtaskRetryRegistry
{
    /// <summary>Why the task of an attempt stopped by a retry ended.</summary>
    public const string Reason = "retry requested";

    private readonly Lock _gate = new();
    private readonly Dictionary<(string JobId, string SubtaskId), Attempt> _running = [];
    private readonly Dictionary<(string JobId, string SubtaskId), SubtaskRetry> _requested = [];

    /// <summary>Registers the attempt that is running, which <paramref name="stop"/> ends; dispose it when the attempt is over.</summary>
    public IDisposable Track(string jobId, string subtaskId, Action stop)
    {
        var attempt = new Attempt(this, (jobId, subtaskId), stop);
        lock (_gate)
        {
            _running[attempt.Key] = attempt;
            // A request nobody read was meant for an earlier attempt.
            _requested.Remove(attempt.Key);
        }
        return attempt;
    }

    /// <summary>Keeps the request and stops the running attempt; false when none runs.</summary>
    public bool Request(string jobId, string subtaskId, SubtaskRetry retry)
    {
        Attempt? attempt;
        lock (_gate)
        {
            if (!_running.TryGetValue((jobId, subtaskId), out attempt))
                return false;
            _requested[attempt.Key] = retry;
        }
        // Outside the lock: stopping may run code that comes back here.
        attempt.Stop();
        return true;
    }

    /// <summary>Whether an attempt of the subtask that can be stopped is running.</summary>
    public bool IsRunning(string jobId, string subtaskId)
    {
        lock (_gate)
            return _running.ContainsKey((jobId, subtaskId));
    }

    /// <summary>The retry asked of the subtask, which stays for <see cref="Take"/>; null when nobody asked.</summary>
    public SubtaskRetry? Peek(string jobId, string subtaskId)
    {
        lock (_gate)
            return _requested.GetValueOrDefault((jobId, subtaskId));
    }

    /// <summary>The retry asked of the subtask, which is forgotten; null when nobody asked.</summary>
    public SubtaskRetry? Take(string jobId, string subtaskId)
    {
        lock (_gate)
            return _requested.Remove((jobId, subtaskId), out var retry) ? retry : null;
    }

    private sealed class Attempt(SubtaskRetryRegistry owner, (string JobId, string SubtaskId) key, Action stop) : IDisposable
    {
        public (string JobId, string SubtaskId) Key => key;

        public Action Stop => stop;

        public void Dispose()
        {
            // A newer attempt of the same subtask stays.
            lock (owner._gate)
                if (owner._running.TryGetValue(key, out var current) && current == this)
                    owner._running.Remove(key);
        }
    }
}
