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
    bool IsTerminal);

public sealed record HealthInfo(string Status, string Version, int Pid, long WorkingSetBytes);
