using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

public sealed record WorkerHealthStatus(
    string Worker,
    bool Healthy,
    int ConsecutiveFailures,
    DateTimeOffset? CircuitOpenUntil,
    string? LastFailureReason);

public interface IWorkerHealth
{
    bool IsAvailable(string worker);
    WorkerHealthStatus GetStatus(string worker);
    void RecordSuccess(string worker);
    void RecordFailure(string worker, string reason);
}

/// <summary>
/// In-memory circuit breaker per worker. Infrastructure/provider failures (timeouts, denied permissions, rate limits,
/// missing executables) open the circuit for a cooldown period; normal build/test failures of user code do not.
/// </summary>
public sealed class WorkerHealthTracker(IOptions<CapatazOptions>? options = null, TimeProvider? time = null) : IWorkerHealth
{
    private sealed class Entry
    {
        public int ConsecutiveFailures;
        public DateTimeOffset? OpenUntil;
        public string? LastReason;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private CircuitBreakerOptions Config => options?.Value.CircuitBreaker ?? new CircuitBreakerOptions();

    public bool IsAvailable(string worker)
    {
        if (!Config.Enabled || string.IsNullOrWhiteSpace(worker))
            return true;

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(worker, out var entry) || entry.OpenUntil is null)
                return true;
            return now >= entry.OpenUntil.Value;
        }
    }

    public WorkerHealthStatus GetStatus(string worker)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(worker, out var entry))
                return new WorkerHealthStatus(worker, true, 0, null, null);
            var openUntil = entry.OpenUntil is { } until && now < until ? until : (DateTimeOffset?)null;
            return new WorkerHealthStatus(worker, !Config.Enabled || openUntil is null, entry.ConsecutiveFailures, openUntil, entry.LastReason);
        }
    }

    public void RecordSuccess(string worker)
    {
        if (string.IsNullOrWhiteSpace(worker))
            return;
        lock (_gate)
        {
            if (_entries.TryGetValue(worker, out var entry))
            {
                entry.ConsecutiveFailures = 0;
                entry.OpenUntil = null;
                entry.LastReason = null;
            }
        }
    }

    public void RecordFailure(string worker, string reason)
    {
        var cfg = Config;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(worker))
            return;

        var now = _time.GetUtcNow();
        var threshold = Math.Max(1, cfg.FailureThreshold);
        var cooldown = TimeSpan.FromSeconds(Math.Max(1, cfg.CooldownSeconds));
        lock (_gate)
        {
            if (!_entries.TryGetValue(worker, out var entry))
            {
                entry = new Entry();
                _entries[worker] = entry;
            }
            entry.ConsecutiveFailures++;
            entry.LastReason = reason;
            if (entry.ConsecutiveFailures >= threshold)
                entry.OpenUntil = now.Add(cooldown);
        }
    }

    /// <summary>
    /// True when the failure reflects provider/runner health (timeout, denied action, rate limit, auth, crash) rather
    /// than normal user-code build/test errors.
    /// </summary>
    public static bool IsHealthFailure(string? reason, bool timedOut)
    {
        if (timedOut)
            return true;
        if (string.IsNullOrWhiteSpace(reason))
            return false;
        return reason.StartsWith(WorkerFailures.Denied, StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith(WorkerFailures.Stuck, StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith("worker error:", StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith("worker timed out", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("429", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("not found on PATH", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);
    }
}
