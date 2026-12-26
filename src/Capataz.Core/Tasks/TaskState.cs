using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Tasks;

public enum CapatazTaskStatus
{
    Queued,
    Running,
    Verifying,
    /// <summary>Verified and approved: the test command passed.</summary>
    Approved,
    /// <summary>Verified and rejected: the test command failed.</summary>
    Rejected,
    Failed,
    Cancelled,
}

/// <summary>State of a task, always derived by folding its events.</summary>
public sealed class TaskState
{
    public required string Id { get; init; }
    public CapatazTaskStatus Status { get; internal set; }
    public required string RepoPath { get; init; }
    public required string Prompt { get; init; }
    /// <summary>Short title (a subtask's title); used as the commit subject when present.</summary>
    public string? Title { get; init; }
    public required string Worker { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? MemberId { get; init; }
    public string? ResumeSession { get; init; }
    public bool KeepSession { get; init; }
    public string? TestCommand { get; init; }
    /// <summary>Compile check run in the live worktree before the task ends; null = none.</summary>
    public string? CheckCommand { get; init; }
    public int TimeoutSeconds { get; init; }
    public required string BaseRef { get; init; }
    public required string BaseCommit { get; init; }
    public string Branch { get; internal set; } = "";
    public string? WorktreePath { get; internal set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; internal set; }
    /// <summary>The last run of the worker, with the tokens, cost and time of every run (a warm repair adds runs).</summary>
    public WorkerFinished? WorkerResult { get; internal set; }
    public ChangesCommitted? Changes { get; internal set; }
    public VerifyFinished? Verification { get; internal set; }
    /// <summary>The worker answered and succeeded without changing any file.</summary>
    public bool NoChanges { get; internal set; }
    /// <summary>Why the task failed or was cancelled.</summary>
    public string? Reason { get; internal set; }
    public FailureCategory? FailureCategory { get; internal set; }
    public int LastSeq { get; internal set; }
    public string? JobId { get; init; }
    public string? SubtaskId { get; init; }
    /// <summary>Branches of the dependencies, merged before the worker starts; never the task's own.</summary>
    public IReadOnlyList<string> MergeBranches { get; init; } = [];
    /// <summary>
    /// The task starts from its own branch, which holds the unfinished work of another worker, instead of creating it:
    /// <see cref="TaskCreated"/> lists that branch among the ones to merge.
    /// </summary>
    public bool ContinuesBranch { get; init; }
    /// <summary>Globs of the contract files of the delivery; empty = the task has none to respect.</summary>
    public IReadOnlyList<string> ContractFiles { get; init; } = [];
    /// <summary>The task is the one that writes the contract files.</summary>
    public bool ContractOwner { get; init; }
    public string? HeadCommit { get; internal set; }

    public bool IsTerminal => Status is CapatazTaskStatus.Approved or CapatazTaskStatus.Rejected
        or CapatazTaskStatus.Failed or CapatazTaskStatus.Cancelled;

    public string Summary => Status switch
    {
        CapatazTaskStatus.Queued => "queued",
        CapatazTaskStatus.Running => "worker running",
        CapatazTaskStatus.Verifying => "verifying",
        CapatazTaskStatus.Approved => "verified and approved",
        CapatazTaskStatus.Rejected => "verified and rejected (tests failed)",
        CapatazTaskStatus.Failed => $"failed: {Reason}",
        CapatazTaskStatus.Cancelled => $"cancelled: {Reason}",
        _ => Status.ToString(),
    };
}

public static class TaskProjection
{
    /// <summary>Folds an ordered event stream into the task state. Returns null for an empty stream.</summary>
    public static TaskState? Fold(IEnumerable<TaskEvent> events)
    {
        TaskState? state = null;
        foreach (var e in events)
            state = Apply(state, e);
        return state;
    }

    public static TaskState Apply(TaskState? state, TaskEvent e)
    {
        if (e.Type == EventTypes.TaskCreated)
        {
            if (state is not null)
                throw new InvalidOperationException($"Task {e.TaskId} has more than one {EventTypes.TaskCreated} event.");
            var c = e.GetPayload<TaskCreated>();
            var branch = c.Branch ?? BranchName(e.TaskId);
            var merges = c.MergeBranches ?? [];
            return new TaskState
            {
                Id = e.TaskId,
                Status = CapatazTaskStatus.Queued,
                RepoPath = c.RepoPath,
                Prompt = c.Prompt,
                Title = c.Title,
                Worker = c.Worker,
                Model = c.Model,
                Effort = c.Effort,
                MemberId = c.MemberId,
                ResumeSession = c.ResumeSession,
                KeepSession = c.KeepSession,
                TestCommand = c.TestCommand,
                CheckCommand = c.CheckCommand,
                TimeoutSeconds = c.TimeoutSeconds,
                BaseRef = c.BaseRef,
                BaseCommit = c.BaseCommit,
                Branch = branch,
                JobId = e.JobId,
                SubtaskId = e.SubtaskId,
                MergeBranches = [.. merges.Where(b => b != branch)],
                ContinuesBranch = merges.Contains(branch),
                ContractFiles = c.ContractFiles ?? [],
                ContractOwner = c.ContractOwner,
                CreatedAt = e.OccurredAt,
                UpdatedAt = e.OccurredAt,
                LastSeq = e.Seq,
            };
        }

        if (state is null)
            throw new InvalidOperationException($"Task {e.TaskId}: first event must be {EventTypes.TaskCreated}, got {e.Type}.");

        switch (e.Type)
        {
            case EventTypes.WorktreeCreated:
                var w = e.GetPayload<WorktreeCreated>();
                state.WorktreePath = w.Path;
                state.Branch = w.Branch;
                state.HeadCommit = w.HeadCommit;
                state.Status = CapatazTaskStatus.Running;
                break;
            case EventTypes.WorkerStarted:
                state.Status = CapatazTaskStatus.Running;
                break;
            case EventTypes.WorkerFinished:
                state.WorkerResult = WorkerFinished.Accumulate(state.WorkerResult, e.GetPayload<WorkerFinished>());
                break;
            case EventTypes.ChangesCommitted:
                state.Changes = e.GetPayload<ChangesCommitted>();
                break;
            case EventTypes.VerifyStarted:
                state.Status = CapatazTaskStatus.Verifying;
                break;
            case EventTypes.VerifyFinished:
                state.Verification = e.GetPayload<VerifyFinished>();
                break;
            case EventTypes.TaskCompleted:
                var completed = e.GetPayload<TaskCompleted>();
                state.Status = completed.Approved ? CapatazTaskStatus.Approved : CapatazTaskStatus.Rejected;
                state.NoChanges = completed.NoChanges;
                break;
            case EventTypes.TaskFailed:
                var failed = e.GetPayload<TaskFailed>();
                state.Status = CapatazTaskStatus.Failed;
                state.Reason = failed.Reason;
                state.FailureCategory = failed.Category;
                break;
            case EventTypes.TaskCancelled:
                state.Status = CapatazTaskStatus.Cancelled;
                state.Reason = e.GetPayload<TaskCancelled>().Reason;
                break;
            default:
                // Unknown event types are ignored so older code can read newer logs.
                break;
        }

        state.LastSeq = e.Seq;
        state.UpdatedAt = e.OccurredAt;
        return state;
    }

    public static string BranchName(string taskId) => $"capataz/{taskId}";
}
