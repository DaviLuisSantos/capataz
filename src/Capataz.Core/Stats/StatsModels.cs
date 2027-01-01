namespace Capataz.Core.Stats;

public sealed record CostPair(decimal MoneyUsd, decimal SubscriptionEquivalentUsd);

/// <summary><see cref="CallsWithoutUsage"/> counts the calls that recorded no token data: their tokens add up as zero.</summary>
public sealed record Totals(
    long InputTokens,
    long OutputTokens,
    CostPair Cost,
    long DurationMs,
    int Calls,
    long CachedInputTokens = 0,
    long CacheWriteInputTokens = 0,
    int CallsWithoutUsage = 0);

public sealed record WorkerStats(string Worker, bool Paid, Totals Totals);

public sealed record ProviderStats(string Provider, bool Paid, Totals Totals);

/// <summary>Date is yyyy-MM-dd (UTC).</summary>
public sealed record DayStats(string Date, Totals Totals, int Jobs);

public sealed record RoleStats(Totals Lead, Totals Workers, Totals Escalation, Totals? Advisor = null, Totals? Reviewer = null);

public sealed record RequestEfficiencyBucket(
    string Key, int Invocations, int ApiRequests, int Retries, int RateLimitHits, int Errors,
    long InputTokens, long OutputTokens, long CachedInputTokens, long DurationMs);

public sealed record RequestEfficiencyReport(
    DateTimeOffset From, DateTimeOffset To, int Jobs, int ApprovedJobs, int FailedJobs,
    double SuccessRate, int TotalApiRequests, double RequestsPerApprovedJob,
    IReadOnlyList<RequestEfficiencyBucket> ByRole, IReadOnlyList<RequestEfficiencyBucket> ByProvider)
{
    public RequestBaseline? PreviousPeriod { get; init; }
    public bool PartialCoverage { get; init; }
}

public sealed record RequestBaseline(DateTimeOffset From, DateTimeOffset To, int Jobs, int ApprovedJobs,
    int Requests, double? RequestsPerApprovedJob, double? SuccessRate);

public sealed record LeadStats(
    int Plans,
    int Turns,
    long CacheReadTokens,
    long CacheWriteTokens,
    IReadOnlyDictionary<string, int> PlansByModel,
    int CodexPlans);

/// <summary>
/// Calls that recorded a route, how many ran with another worker, model or effort than planned, and the count of
/// all calls by reason.
/// </summary>
public sealed record RouteStats(int Calls, int Diverged, IReadOnlyDictionary<string, int> ByReason);

/// <summary>
/// The verdicts of the approved jobs reviewed by hand in the period (the latest review of each job, by when it was
/// made). <see cref="FalseGreenRate"/> is Wrong / Reviewed: an approved job that was wrong; partial ones are counted apart.
/// </summary>
public sealed record ReviewStats(int Reviewed, int Correct, int Wrong, int Partial, double FalseGreenRate);

/// <summary>What became of a job: the values of <see cref="OutcomeStats.Outcome"/>.</summary>
public static class JobOutcomes { public const string Used = "used", Answered = "answered", Pending = "pending", Discarded = "discarded", Failed = "failed", Experiment = "experiment", None = "none"; }

public sealed record OutcomeStats(string Outcome, int Jobs, Totals Totals);

public static class JobActivities
{
    public const string Conversation = "conversation", Question = "question", Planning = "planning",
        Code = "code", Unclassified = "unclassified";
}

public sealed record ModelStats(string Model, Totals Totals);

public sealed record ActivityStats(string Activity, int Jobs, Totals Totals, double AverageLatencyMs,
    IReadOnlyList<ModelStats> ByModel);

public sealed record StatsReport(
    DateTimeOffset From,
    DateTimeOffset To,
    int Jobs,
    int Approved,
    double ApprovalRate,
    Totals Total,
    RoleStats ByRole,
    IReadOnlyList<WorkerStats> ByWorker,
    IReadOnlyList<DayStats> ByDay,
    LeadStats? Lead = null,
    RouteStats? Routes = null,
    ReviewStats? Reviews = null,
    IReadOnlyList<ProviderStats>? ByProvider = null,
    SwarmStats? Swarm = null,
    IReadOnlyList<OutcomeStats>? ByOutcome = null,
    IReadOnlyList<ActivityStats>? ByActivity = null,
    ResilienceStats? Resilience = null,
    DeliveryStats? Delivery = null);

public interface IStatsService
{
    Task<StatsReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
    Task<RequestEfficiencyReport> GetEfficiencyAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}
