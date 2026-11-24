using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Core.Events;

public static class JobEventTypes
{
    public const string JobCreated = "job.created";
    public const string PlanRequested = "plan.requested";
    public const string PlanCreated = "plan.created";
    public const string PlanRejected = "plan.rejected";
    public const string SubtaskScheduled = "subtask.scheduled";
    public const string SubtaskSkipped = "subtask.skipped";
    public const string JobCompleted = "job.completed";
    public const string JobFailed = "job.failed";
    public const string JobCancelled = "job.cancelled";

    public static bool IsTerminal(string type) =>
        type is JobCompleted or JobFailed or JobCancelled;
}

public sealed record JobCreated(
    string RepoPath,
    string Prompt,
    string? TestCommand,
    string? BuildCommand,
    IReadOnlyList<string> AllowedWorkers,
    string BaseRef,
    string BaseCommit,
    bool PlanOnly);

public sealed record PlanRequested(int Attempt, string Lead, bool Lean, string? PreviousError);

public sealed record LeadUsage(TokenUsage? Tokens, decimal? CostUsd, long DurationMs, string? Model, bool Lean);

public sealed record PlanCreated(
    int Attempt,
    Plan Plan,
    IReadOnlyList<AddedDependency> AddedDependencies,
    IReadOnlyList<LeadUsage> Attempts);

public sealed record PlanRejected(string Reason, IReadOnlyList<LeadUsage> Attempts);

public sealed record SubtaskScheduled(
    string SubtaskId,
    string TaskId,
    string Worker,
    string Branch,
    IReadOnlyList<string> MergeBranches);

public sealed record SubtaskSkipped(string SubtaskId, string Reason);

public sealed record JobCompleted(
    bool PlanOnly,
    IReadOnlyList<string> CompletedSubtasks,
    IReadOnlyList<string> Branches);

public sealed record JobFailed(string Reason, IReadOnlyList<string> CompletedSubtasks);

public sealed record JobCancelled(string Reason, IReadOnlyList<string> CompletedSubtasks);
