
namespace Capataz.Core.Contracts;

public enum BalanceState { Unknown, Available, Empty }

/// <summary>Whether a pay-per-use worker's account can pay for a run, read before the worker is offered or started.</summary>
public interface IWorkerBalance
{
    /// <summary>Unknown for a worker without a balance to read, and whenever the reading fails: that never excludes.</summary>
    Task<BalanceState> CheckAsync(string worker, CancellationToken ct);
}

/// <summary>Point-in-time view of a free-tier provider's counters and daily window.</summary>
public sealed record FreeQuotaSnapshot(
    string Provider,
    string? Model,
    int UsedRequestsToday,
    int? DailyRequestLimit,
    int RequestsLastMinute,
    int? RequestsPerMinuteLimit,
    long TokensLastMinute,
    int? TokensPerMinuteLimit,
    double UsedPercent,
    bool DailyExhausted,
    DateTimeOffset? CooldownUntil,
    DateTimeOffset ResetsAt);

/// <param name="Paced">Only the per-minute window is full: the same request goes through at <paramref name="RetryAt"/>.</param>
public sealed record FreeQuotaGateResult(bool Allowed, string? Reason, DateTimeOffset? RetryAt, bool Paced = false);

public interface IFreeQuotaTracker
{
    FreeQuotaGateResult CanAccept(string provider, string? model = null, long estimatedInputTokens = 0);

    /// <summary>
    /// <see cref="CanAccept"/> that also takes the slot when allowed, in one step, so calls made at the same time cannot all
    /// see the last one free. The <see cref="RecordAttempt"/> of that call then does not count it again.
    /// </summary>
    FreeQuotaGateResult TryStart(string provider, string? model = null, long estimatedInputTokens = 0) =>
        CanAccept(provider, model, estimatedInputTokens);

    void RecordAttempt(string provider, string? model, long inputTokens, bool rateLimited, bool dailyExhausted, int? cooldownSeconds = null);

    /// <summary>Gives back a slot taken by <see cref="TryStart"/> for a request that did not go to that model.</summary>
    void ReleaseUnsent(string provider, string model) { }

    void SyncProviderDailyUsage(string provider, int usedRequestsToday, int? dailyLimit = null);
    FreeQuotaSnapshot GetSnapshot(string provider, string? model = null);
    IReadOnlyList<FreeQuotaSnapshot> GetAllSnapshots();
}
