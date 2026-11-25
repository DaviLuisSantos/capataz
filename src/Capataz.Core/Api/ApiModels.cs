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
    string? EscalatedTo = null);

public sealed record HealthInfo(string Status, string Version, int Pid, long WorkingSetBytes);
