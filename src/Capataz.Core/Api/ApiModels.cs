using Capataz.Core.Git;
using Capataz.Core.Jobs;

namespace Capataz.Core.Api;

public sealed record JobSummary(
    string Id,
    JobStatus Status,
    string RepoPath,
    string Prompt,
    decimal EstimatedCostUsd,
    long DurationMs,
    DateTimeOffset CreatedAt,
    bool IsTerminal,
    string? Reason = null,
    string? FailureKind = null,
    bool SkipPlan = false,
    bool Unverified = false,
    string? EscalatedTo = null,
    string? ContinuesFrom = null,
    string? IntegrationBranch = null,
    bool Question = false,
    string? Warning = null,
    RouteDecision? Decision = null,
    bool NoChanges = false,
    string? Partial = null,
    bool ContextCut = false,
    RemoteBehind? Behind = null,
    bool Merged = false,
    bool Discarded = false,
    string? WorkspaceId = null,
    bool Chat = false,
    bool WaitingApproval = false,
    string Kind = "code",
    int Artifacts = 0,
    bool WaitingInput = false,
    bool Deferred = false,
    bool Paired = false,
    bool Paused = false,
    string? TeamProfile = null,
    JobWait? WaitsFor = null,
    string? VersionOf = null);

/// <summary>An answer that has every word searched for: its job and the text around the first of them.</summary>
public sealed record AnswerHit(string JobId, string Snippet, DateTimeOffset At);

/// <summary>Body of <c>POST /jobs/{id}/review</c>: Verdict is correct, wrong or partial (or certo, errado, parcial).</summary>
public sealed record JobReviewRequest(string? Verdict, string? Note);

public sealed record MergeResponse(string Status, string? Branch, string? Commit, string? Message);

public static class MergeStatuses
{
    public const string Merged = "merged";
    /// <summary>The automatic merge decided to leave the branch for the user.</summary>
    public const string Skipped = "skipped";
    public const string NotFound = "not_found";
    public const string NotFinished = "not_finished";
    public const string NoIntegration = "no_integration";
    public const string Dirty = "dirty";
    public const string Detached = "detached";
    public const string Conflict = "conflict";
    /// <summary>A file the merge has to replace is open in another program; the message names it.</summary>
    public const string Locked = "locked";
    /// <summary>The user's branch has commits the job was not verified with: it is verified with them, and then merged.</summary>
    public const string Outdated = "outdated";
}

public sealed record WorkerMemoryInfo(string Name, int Pid, long Bytes);

/// <summary>
/// <c>GET /health</c>. <c>RunningJobs</c> is null from a server older than that field; <c>ConfigPendingRestart</c> says
/// that the config files differ from what the server started with.
/// </summary>
public sealed record HealthInfo(
    string Status,
    string Version,
    int Pid,
    long WorkingSetBytes,
    long WorkersBytes = 0,
    long TotalBytes = 0,
    long? SystemTotalBytes = null,
    long? SystemAvailableBytes = null,
    IReadOnlyList<WorkerMemoryInfo>? Workers = null,
    int? RunningJobs = null,
    bool ConfigPendingRestart = false);

/// <summary>API spend reported for the currently active key of a provider.</summary>
public sealed record KeySpendDto(
    string Provider,
    string KeyHash,
    decimal? UsageUsd,
    decimal? UsageDailyUsd,
    decimal? UsageWeeklyUsd,
    decimal? UsageMonthlyUsd,
    decimal? LimitUsd,
    decimal? LimitRemainingUsd,
    decimal LocalSpentUsd);

/// <summary><c>GET /admin/update/available</c>: the running version against the newest release of the channel.</summary>
public sealed record UpdateAvailability(
    string Current,
    string? Latest,
    string Channel,
    bool Available,
    DateTimeOffset? CheckedAt);
