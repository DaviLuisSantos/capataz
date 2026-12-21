using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Interface for workers to access the job's task list, claim subtasks, and report progress.</summary>
public interface IWorkerTaskList
{
    /// <summary>Gets subtasks whose dependencies are satisfied and that are not yet claimed/completed.</summary>
    Task<IReadOnlyList<SubtaskStatusInfo>> GetAvailableSubtasksAsync(string jobId, CancellationToken ct = default);

    /// <summary>Atomically claims a subtask for the given worker. Returns true if the claim succeeded.</summary>
    Task<bool> ClaimSubtaskAsync(string jobId, string subtaskId, string workerName, CancellationToken ct = default);

    /// <summary>Updates progress of a claimed subtask.</summary>
    Task UpdateProgressAsync(string jobId, string subtaskId, SubtaskExecutionStatus status, string? note = null, CancellationToken ct = default);

    /// <summary>Marks a subtask as completed with its result.</summary>
    Task CompleteSubtaskAsync(string jobId, string subtaskId, SubtaskOutcome outcome, CancellationToken ct = default);

    /// <summary>Releases a claim (e.g., on worker failure or cancellation).</summary>
    Task ReleaseClaimAsync(string jobId, string subtaskId, string workerName, CancellationToken ct = default);

    /// <summary>Gets the current status of all subtasks in the job.</summary>
    Task<JobTaskListSnapshot> GetSnapshotAsync(string jobId, CancellationToken ct = default);

    /// <summary>Initializes the task list for a job from a plan (when no PlanCreated event exists yet).</summary>
    Task InitializeFromPlanAsync(string jobId, Plan plan, IReadOnlyCollection<string>? alreadySucceeded = null, CancellationToken ct = default);
}

/// <summary>Information about a subtask's availability for claiming.</summary>
public sealed record SubtaskStatusInfo(
    string SubtaskId,
    string Title,
    string Worker,
    SubtaskExecutionStatus Status,
    IReadOnlyList<string> DependsOn,
    string? ClaimedBy = null,
    string? ProgressNote = null);

/// <summary>Snapshot of the entire job's task list.</summary>
public sealed record JobTaskListSnapshot(
    string JobId,
    IReadOnlyList<SubtaskStatusInfo> Subtasks,
    DateTimeOffset UpdatedAt);
