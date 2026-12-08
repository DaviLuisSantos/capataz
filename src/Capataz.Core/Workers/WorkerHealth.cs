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
            if (IsImmediateFailure(reason))
                entry.OpenUntil = now.Add(TimeSpan.FromSeconds(Math.Max(1, cfg.FatalCooldownSeconds)));
            else if (entry.ConsecutiveFailures >= threshold)
                entry.OpenUntil = now.Add(cooldown);
        }
    }

    /// <summary>
    /// Fatal provider/account failures (empty balance, bad key, unauthorized, missing CLI) open the circuit on the very first failure.
    /// </summary>
    public static bool IsImmediateFailure(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return false;
        return reason.Contains("insufficient balance", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("402", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("billing", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("invalid api key", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("auth_failed", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("401", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("403", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("not found on PATH", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the failure reflects provider/runner health (timeout, denied action, rate limit, auth, quota, crash) rather
    /// than normal user-code build/test errors.
    /// </summary>
    public static bool IsHealthFailure(string? reason, bool timedOut)
    {
        if (timedOut)
            return true;
        if (string.IsNullOrWhiteSpace(reason))
            return false;
        return IsImmediateFailure(reason)
            || reason.StartsWith(WorkerFailures.Denied, StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith(WorkerFailures.Stuck, StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith("worker error:", StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith("worker timed out", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("429", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("service unavailable", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("econnrefused", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("HTTP 500", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("HTTP 502", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase);
    }
}
