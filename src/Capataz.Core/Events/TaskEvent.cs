using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Git;
using Capataz.Core.Workers;

namespace Capataz.Core.Events;

/// <summary>A durable event from the append-only log.</summary>
public sealed record TaskEvent(long Id, string TaskId, int Seq, string Type, DateTimeOffset OccurredAt, JsonElement Payload, string? JobId = null, string? SubtaskId = null)
{
    public T GetPayload<T>()
    {
        var value = Payload.Deserialize<T>(CapatazJson.Options)
            ?? throw new InvalidOperationException($"Event {TaskId}#{Seq} ({Type}) has an empty payload.");
        if (Payload.ValueKind == JsonValueKind.Object
            && !Payload.TryGetProperty("category", out _)
            && !Payload.TryGetProperty("Category", out _))
        {
            if (value is JobFailed jf)
                return (T)(object)(jf with { Category = FailureCategoryClassifier.Classify(jf.Reason) });
            if (value is TaskFailed tf)
                return (T)(object)(tf with { Category = FailureCategoryClassifier.Classify(tf.Reason) });
        }
        return value;
    }
}

public static class EventTypes
{
    public const string TaskCreated = "task.created";
    public const string WorktreeCreated = "worktree.created";
    public const string WorktreeSetup = "worktree.setup";
    public const string WorkerStarted = "worker.started";
    public const string WorkerFinished = "worker.finished";
    /// <summary>A running worker stopped giving output: see <see cref="Events.WorkerSilent"/>.</summary>
    public const string WorkerSilent = "worker.silent";
    /// <summary>A silent worker gave output again: see <see cref="Events.WorkerResumed"/>.</summary>
    public const string WorkerResumed = "worker.resumed";
    public const string ChangesCommitted = "changes.committed";
    /// <summary>The backend regenerated a lockfile after the worker changed a manifest (one event per folder).</summary>
    public const string DependenciesSynced = "dependencies.synced";
    public const string VerifyStarted = "verify.started";
    public const string VerifyFinished = "verify.finished";
    /// <summary>Existing tests the worker changed were restored from the base before verifying, or tampering was found.</summary>
    public const string TestsGuarded = "tests.guarded";
    /// <summary>Contract files changed by a subtask that does not own them, or unduly by a repair, were restored: see <see cref="Events.ContractGuarded"/>.</summary>
    public const string ContractGuarded = "contract.guarded";
    public const string TaskCompleted = "task.completed";
    public const string TaskFailed = "task.failed";
    public const string TaskCancelled = "task.cancelled";
    /// <summary>The trajectory rule cancelled a run that was not progressing (<c>Capataz:Trajectory:EarlyEscalate</c>).</summary>
    public const string TrajectoryEscalated = "trajectory.escalated";
    /// <summary>The user's checkout changed while a worker ran: see <see cref="Events.CheckoutChanged"/>.</summary>
    public const string CheckoutChanged = "checkout.changed";
    /// <summary>A worker gets another round in its live worktree because the result does not compile: see <see cref="Events.WarmRepairStarted"/>.</summary>
    public const string WarmRepairStarted = "task.warm_repair";
    /// <summary>A worker that was not progressing was told so: see <see cref="Events.WorkerNudged"/>.</summary>
    public const string WorkerNudged = "worker.nudged";
    /// <summary>A subscription usage reading, in the stream "quota" (not a task).</summary>
    public const string QuotaRead = "quota.read";
    /// <summary>A free-tier API attempt recorded in the stream "free-quota".</summary>
    public const string FreeQuotaUsage = "free_quota.usage";

    // Non-durable, streamed only.
    public const string WorkerOutput = "worker.output";
    public const string VerifyOutput = "verify.output";
    public const string WorkerActivity = "worker.activity";
    public const string AnswerDelta = "answer.delta";
    /// <summary>The state of one tool call (payload: <c>ToolCall</c>); recorded in <c>logs/&lt;jobId&gt;.activity.jsonl</c>, not in the event store.</summary>
    public const string ToolCall = "tool.call";

    public static bool IsTerminal(string type) =>
        type is TaskCompleted or TaskFailed or TaskCancelled;
}

public sealed record TaskCreated(
    string RepoPath,
    string Prompt,
    string Worker,
    string? TestCommand,
    int TimeoutSeconds,
    string BaseRef,
    string BaseCommit,
    IReadOnlyList<string>? MergeBranches = null,
    string? Branch = null,
    string? Title = null,
    string? Model = null,
    string? Effort = null,
    string? CheckCommand = null,
    IReadOnlyList<string>? ContractFiles = null,
    bool ContractOwner = false,
    string? MemberId = null,
    string? ResumeSession = null,
    bool KeepSession = false);

public sealed record WorktreeCreated(
    string Path,
    string Branch,
    string BaseCommit,
    string? HeadCommit = null,
    IReadOnlyList<string>? MergedBranches = null);

public sealed record WorktreeSetupFinished(
    IReadOnlyList<string> CopiedFiles,
    string? SetupCommand,
    bool Succeeded,
    long DurationMs,
    string? Error = null,
    IReadOnlyList<DirectoryCloneStats>? Directories = null);

/// <summary>Model and Effort are the ones the run really uses (the task's, else the worker's own default); null when unknown.</summary>
public sealed record WorkerStarted(string Worker, string? Model = null, string? Effort = null);

/// <summary>Ephemeral partial answer text. Reset = true discards the draft (a new attempt starts).</summary>
public sealed record AnswerDelta(string Text, bool Reset = false);

public sealed record WorkerFinished(
    int ExitCode,
    TokenUsage? Tokens,
    long DurationMs,
    bool TimedOut,
    bool Cancelled,
    string? FinalMessage,
    decimal? EstimatedCostUsd = null,
    bool StepLimitHit = false,
    // How the run moved the subscription windows (Claude only, null when its stream had no rate_limit_event).
    QuotaDelta? Quota = null,
    // Trajectory signals of the run (tool calls, file changes, errors) and the early-escalation rule's verdict.
    TrajectorySummary? Trajectory = null,
    string? SessionId = null, string? SessionDir = null, string? SessionKey = null, string? ResumedFrom = null,
    bool SessionCompacted = false,
    ApiCallMetrics? ApiCalls = null)
{
    /// <summary>The later run, with the tokens, cost and time of both: a warm repair adds runs to its task.</summary>
    public static WorkerFinished Accumulate(WorkerFinished? earlier, WorkerFinished later) => earlier is null
        ? later
        : later with
        {
            Tokens = earlier.Tokens is null ? later.Tokens : later.Tokens is null ? earlier.Tokens : earlier.Tokens.Add(later.Tokens),
            EstimatedCostUsd = earlier.EstimatedCostUsd is null ? later.EstimatedCostUsd : earlier.EstimatedCostUsd + (later.EstimatedCostUsd ?? 0),
            DurationMs = earlier.DurationMs + later.DurationMs,
            ApiCalls = earlier.ApiCalls?.Add(later.ApiCalls) ?? later.ApiCalls,
        };
}

/// <summary>The worker has given no output since <paramref name="Since"/>.</summary>
public sealed record WorkerSilent(DateTimeOffset Since);

public sealed record WorkerResumed();

/// <param name="Rule">One of <see cref="Capataz.Core.Workers.NudgeRules"/>.</param>
/// <param name="Delivered">False when the worker takes no message in its session: the notice was only recorded.</param>
public sealed record WorkerNudged(string Rule, string Text, bool Delivered);

/// <summary>Files: paths relative to the repository, at most 20; Total: how many changed.</summary>
public sealed record CheckoutChanged(string Worker, IReadOnlyList<string> Files, int Total, string? SubtaskId = null);

public sealed record TrajectoryEscalated(string Reason, TrajectorySummary Trajectory);

public sealed record ChangesCommitted(string Commit, IReadOnlyList<string> Files);

public sealed record DependenciesSynced(
    string Directory,
    string Command,
    bool Succeeded,
    int ExitCode,
    bool TimedOut,
    long DurationMs,
    IReadOnlyList<string> OutputTail);

public sealed record VerifyStarted(string Command, string Commit);

public sealed record VerifyFinished(
    bool Passed,
    int ExitCode,
    bool TimedOut,
    long DurationMs,
    IReadOnlyList<string> OutputTail);

public sealed record TestsGuarded(IReadOnlyList<string> Restored, IReadOnlyList<string> Findings);

public sealed record ContractGuarded(IReadOnlyList<string> Restored);

/// <param name="DoneOutside">With <paramref name="NoChanges"/>: the worker says it did what was asked outside the repository.</param>
public sealed record TaskCompleted(
    bool Approved, bool Verified = true, string? Warning = null, bool NoChanges = false, string? Partial = null, bool DoneOutside = false);

public sealed record TaskFailed(string Reason, FailureCategory Category = FailureCategory.Other);

public sealed record TaskCancelled(string Reason);

public sealed record WarmRepairStarted(int Attempt, string Command, IReadOnlyList<string> FailureTail);
