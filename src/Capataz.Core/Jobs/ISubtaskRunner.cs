using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Runs one subtask as a task. Writes <c>subtask.scheduled</c> before queueing the task.</summary>
public interface ISubtaskRunner
{
    Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct);

    /// <summary>
    /// The same run, in the order of <paramref name="turn"/>. A runner that prepares something before it queues the subtask does it
    /// first and only queues in turn; one that does not know turns is called in turn.
    /// </summary>
    async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, StartTurn turn, CancellationToken ct)
    {
        await turn.WaitAsync(ct).ConfigureAwait(false);
        var run = RunAsync(request, ct);
        turn.Give();
        return await run.ConfigureAwait(false);
    }
}

/// <summary>
/// Keeps the order in which the scheduler started the ready subtasks until they are queued: the queue serves them as they come.
/// They are prepared at the same time; only the queueing waits for the one before, and never the run. The exception is a job with
/// scouts: a scout is a run of its own that may take minutes, so a subtask that starts one holds nobody, and the order is not kept.
/// </summary>
/// <param name="previous">The <see cref="Given"/> of the subtask started before in the same pass; null for the first.</param>
public sealed class StartTurn(Task? previous)
{
    private readonly TaskCompletionSource _given = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends when this subtask and all before it were queued or will not be, or when a scout released it.</summary>
    public Task Given => _given.Task;

    public Task WaitAsync(CancellationToken ct) => previous?.WaitAsync(ct) ?? Task.CompletedTask;

    /// <summary>This subtask was queued, or ended without being. The next one still waits for those before this one.</summary>
    public void Give()
    {
        if (previous is null || previous.IsCompleted)
            _given.TrySetResult();
        else
            _ = previous.ContinueWith(_ => _given.TrySetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The next one goes ahead without waiting for this one nor for those before it.</summary>
    public void Release() => _given.TrySetResult();
}

public sealed record SubtaskRunRequest(
    string JobId,
    Subtask Subtask,
    string RepoPath,
    string JobPrompt,
    string BaseRef,
    string BaseCommit,
    string Branch,
    IReadOnlyList<string> MergeBranches,
    string? BuildCommand,
    int TimeoutSeconds,
    bool Question = false,
    string? RepoMap = null,
    string? Model = null,
    string? Effort = null,
    string? Context = null,
    RouteResolution? Route = null,
    bool WholeJob = false,
    bool ReproTest = false,
    string? Memory = null,
    string? Handoff = null,
    string? DependencyReports = null,
    string? ProjectContext = null,
    bool Chat = false,
    string? ContextPacket = null,
    string? WorkerRules = null,
    IReadOnlyList<string>? ContractFiles = null,
    bool ContractOwner = false,
    PriorAttempt? Continues = null,
    bool Swarm = false,
    string? SwarmNotes = null,
    /// <summary>What the other subtasks of the plan edit; set only when the list of this one is a guess.</summary>
    IReadOnlyList<string>? OthersFiles = null,
    /// <summary>The repository catalog and the bodies of the skills that match the request; only for a change.</summary>
    string? Standards = null,
    string? MemberId = null,
    string? ResumeSession = null,
    bool KeepSession = false,
    /// <summary>What the other sessions of the project are doing (<see cref="BoardNote.Text"/>).</summary>
    string? Sessions = null,
    /// <summary>What is known of the attempts before; the runner fills it in when it is null.</summary>
    PriorWork? Prior = null);

/// <summary>An attempt whose partial work, on <paramref name="Branch"/>, the next run continues.</summary>
/// <param name="Granted">What it asked for and now has, when that is why it stopped; null when it was stopped by something else.</param>
public sealed record PriorAttempt(string Worker, string Branch, string Reason, IReadOnlyList<string> Files, string? Granted = null);

/// <param name="PartialCommit">Commit, on the request's branch, of the partial work of an attempt that failed.</param>
/// <param name="Partial">What the worker said is left, also when the work was accepted.</param>
/// <param name="DeadEnds">What the repairs of a subtask that failed tried.</param>
/// <param name="NeedsUser">It failed for something only the user can fix (<see cref="RepairOutcome.Cause"/>).</param>
public sealed record SubtaskOutcome(
    string SubtaskId, string TaskId, bool Succeeded, string? Reason, string? Commit, bool NoChanges = false,
    string? Report = null, IReadOnlyList<string>? ChangedFiles = null, string? PartialCommit = null,
    WorkerHandoff? Handoff = null, string? Partial = null, string? SessionId = null,
    IReadOnlyList<DeadEndEntry>? DeadEnds = null, bool NeedsUser = false);
