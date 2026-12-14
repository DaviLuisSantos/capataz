using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Routing;

public sealed record RouteCandidate(
    string Provider,
    string? Model,
    string? Effort,
    WorkerEntry Entry,
    string? ModelFamily);

public sealed record QuotaPressureSnapshot(
    string Provider,
    WorkerBilling Billing,
    double EffectiveUsedPercent,
    double PacedPercent,
    double ElapsedFraction,
    bool UnderPace,
    double ShadowPrice,
    bool SoftBlockedForUnprotected,
    DateTimeOffset? ResetsAt);

public sealed record RouteScoreBreakdown(
    RouteCandidate Candidate,
    double QualityEstimate,
    double BaseCost,
    double EffortMultiplier,
    double EffectiveCost,
    double ShadowPrice,
    double CacheBonus,
    double LatencyPenalty,
    double TotalScore,
    double Propensity,
    double PlanPenalty = 0 /* the lead's plan, in score points (the lead's shadow price × its cost rank) */);

public sealed record RouteSelectionRequest(
    RouteAction Action,
    string RepoPath,
    IReadOnlyList<string> Candidates,
    bool ForceClaude = false,
    int? PromptTokens = null,
    int Attempt = 1,
    string? PreviousProvider = null,
    string? PreviousModel = null,
    string? PreviousEffort = null,
    string? AuthorModelFamily = null,
    IReadOnlyList<string>? ExcludedProviders = null,
    bool PlanSkipSignals = false,
    bool IsFailover = false,
    string? Complexity = null);

public sealed record RouteSelectionResult(
    bool Found,
    RouteCandidate? Selected,
    string Reason,
    IReadOnlyList<RouteScoreBreakdown> Ranked,
    IReadOnlyList<WorkerExclusion> Excluded,
    string? BlockReason = null);

public interface IRouteSelector
{
    Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct);
}

public static class RouteBlockReasons
{
    public const string NoAvailableWorker = "no_available_worker", QuotaExhausted = "quota_exhausted";
}

public interface IRouteShadowSink
{
    Task RecordAsync(RouteShadowComparison comparison, CancellationToken ct);
}

public static class RoutingModes
{
    public const string Legacy = "legacy", Shadow = "shadow", Active = "active";
}
