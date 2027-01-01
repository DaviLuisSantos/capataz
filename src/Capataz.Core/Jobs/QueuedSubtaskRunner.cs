using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// Runs a subtask as an ordinary task on the shared queue (so MaxConcurrency applies) and waits for its terminal event.
/// </summary>
public sealed class QueuedSubtaskRunner(IEventStore store, TaskQueue queue, TaskService tasks, TaskEventHub hub, CheckPipeline? pipeline,
    ToolCallRecorder? recorder)
    : ISubtaskRunner
{
    private const int FailureTailLines = 20;

    /// <summary>A runner without stage checks, where every job gets the compile check, nor an activity log.</summary>
    public QueuedSubtaskRunner(IEventStore store, TaskQueue queue, TaskService tasks, TaskEventHub hub)
        : this(store, queue, tasks, hub, null, null)
    {
    }

    public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct) => RunAsync(request, new StartTurn(null), ct);

    public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, StartTurn turn, CancellationToken ct)
    {
        var subtask = request.Subtask;
        var taskId = Guid.CreateVersion7().ToString("N");

        if (request is { Question: false, Chat: false, Prior: null })
            request = request with { Prior = await PriorWork.ReadAsync(store, recorder, request).ConfigureAwait(false) };

        // Subscribe before anything is written, so the terminal event cannot be missed.
        using var subscription = hub.Subscribe(taskId);

        await store.AppendAsync(request.JobId, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled(subtask.Id, taskId, subtask.Worker, request.Branch, request.MergeBranches, request.Route,
                request.Continues?.Worker),
            new EventScope(request.JobId, null), CancellationToken.None).ConfigureAwait(false);

        var prompt = SubtaskPrompt.Build(request);
        var budget = Capataz.Core.Budget.FreeCallScope.Current;
        if (budget is { Enforcing: true, Previous: { } checkpoint } && checkpoint.Step == subtask.Id)
        {
            prompt += $"\nResuming {subtask.Id} after a free quota pause. Pending test: {checkpoint.PendingTest}.";
            if (checkpoint.Diff.Length > 0)
                prompt += "\nThe prior diff is restored in the worktree before execution. Review it before proceeding.";
        }
        // Reads the stages of the kind from git, so how long it takes says nothing about who goes first.
        var check = await CheckCommandAsync(request).ConfigureAwait(false);
        // Before the task exists, so that nobody finds one that is not in the queue. A cancelled one goes on: it is ended below.
        await turn.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(
                request.RepoPath,
                prompt,
                subtask.Worker,
                string.IsNullOrWhiteSpace(request.BuildCommand) ? null : request.BuildCommand,
                request.TimeoutSeconds,
                request.BaseRef,
                request.BaseCommit,
                // Its own branch in the list: the task starts from what the worker before left there.
                request.Continues is null ? request.MergeBranches : [.. request.MergeBranches, request.Branch],
                request.Branch,
                subtask.Title,
                subtask.Model ?? request.Model,
                subtask.Effort ?? request.Effort,
                check,
                request.ContractFiles,
                request.ContractOwner, request.MemberId, request.ResumeSession, request.KeepSession),
            new EventScope(request.JobId, subtask.Id), CancellationToken.None).ConfigureAwait(false);
        // A question answers someone waiting at the screen: it goes ahead of batch work.
        queue.Enqueue(taskId, WorkerPrompts.IsReadOnly(prompt) ? TaskPriority.Interactive : TaskPriority.Batch);
        turn.Give();

        await WaitForTerminalAsync(taskId, subscription.Reader, ct).ConfigureAwait(false);

        var state = TaskProjection.Fold(await store.ReadAsync(taskId, 0, CancellationToken.None).ConfigureAwait(false))
            ?? throw new InvalidOperationException($"Task {taskId} has no events.");
        var report = WorkerStatus.Parse(state.WorkerResult?.FinalMessage);
        return ToOutcome(subtask.Id, state) with
        {
            Report = report.Message,
            ChangedFiles = state.Changes?.Files,
            Handoff = report.Handoff,
            Partial = report.Partial,
            SessionId = state.WorkerResult?.SessionId,
        };
    }

    /// <summary>
    /// The check of a subtask without a build command of its own (<see cref="CapatazOptions.VerifyOnlyAtEnd"/>): for a
    /// job of a kind other than code, the commands of its <c>subtask</c> stages; without them, the compile check from the
    /// job's commands or, in a code job that gives none, from the files the worker changes. Null for a question and for a subtask that does not compile alone. Whether it runs is up to
    /// <see cref="RepairOptions.WarmCompileCheck"/>, read by the orchestrator.
    /// </summary>
    public async Task<string?> CheckCommandAsync(SubtaskRunRequest request)
    {
        if (request.Question || !request.Subtask.VerifyAlone || !string.IsNullOrWhiteSpace(request.BuildCommand))
            return null;
        var events = await store.ReadAsync(request.JobId, 0, CancellationToken.None).ConfigureAwait(false);
        if (events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>() is not { } job)
            return null;

        if (pipeline is not null && JobKinds.Normalize(job.Kind) != JobKinds.Code)
        {
            // The files the stages depend on (the timeline of a film) come from the subtasks before, whose branches are merged into
            // this one when it starts: the base of the job does not have them yet.
            foreach (var commit in request.MergeBranches.Reverse().Append(request.BaseCommit))
            {
                var stages = await pipeline.StagesAsync(job, "subtask", commit, CancellationToken.None).ConfigureAwait(false);
                if (stages.Count > 0)
                    return string.Join(" && ", stages.Select(s => s.Command));
            }
        }

        return CompileCheck.CommandFor(request.RepoPath, job.BuildCommand, job.TestCommand)
            ?? (JobKinds.Normalize(job.Kind) == JobKinds.Code ? FastCompileCheck.FromChanges : null);
    }

    private async Task WaitForTerminalAsync(string taskId, System.Threading.Channels.ChannelReader<StreamEvent> reader, CancellationToken ct)
    {
        var cancelSent = false;
        // The subscription is already open, so reading the store now cannot lose the terminal event.
        if (await IsTerminalAsync(taskId).ConfigureAwait(false))
            return;

        while (true)
        {
            try
            {
                if (!await reader.WaitToReadAsync(cancelSent ? CancellationToken.None : ct).ConfigureAwait(false))
                    return;
                while (reader.TryRead(out var e))
                {
                    if (e.Durable && EventTypes.IsTerminal(e.Type))
                        return;
                }
            }
            catch (OperationCanceledException) when (!cancelSent && ct.IsCancellationRequested)
            {
                cancelSent = true;
                await tasks.CancelAsync(taskId, CancellationToken.None).ConfigureAwait(false);
                // The cancel may have raced with the terminal event; the store is the source of truth.
                if (await IsTerminalAsync(taskId).ConfigureAwait(false))
                    return;
            }
        }
    }

    private async Task<bool> IsTerminalAsync(string taskId) =>
        TaskProjection.Fold(await store.ReadAsync(taskId, 0, CancellationToken.None).ConfigureAwait(false))?.IsTerminal == true;

    private static SubtaskOutcome ToOutcome(string subtaskId, TaskState state) => state.Status switch
    {
        CapatazTaskStatus.Approved => new SubtaskOutcome(subtaskId, state.Id, true, null, state.Changes?.Commit, state.NoChanges),
        CapatazTaskStatus.Rejected => new SubtaskOutcome(subtaskId, state.Id, false, $"build failed: {Tail(state)}", state.Changes?.Commit),
        _ => new SubtaskOutcome(subtaskId, state.Id, false, state.Reason ?? state.Summary, state.Changes?.Commit, PartialCommit: PartialCommitOf(state)),
    };

    /// <summary>What a guard rejected is not work to continue from.</summary>
    private static string? PartialCommitOf(TaskState state) =>
        state.Status == CapatazTaskStatus.Failed && state.Reason is { } reason
        && !reason.StartsWith("contract tamper:", StringComparison.Ordinal)
        && !reason.StartsWith("test tamper:", StringComparison.Ordinal)
            ? state.Changes?.Commit
            : null;

    private static string Tail(TaskState state)
    {
        var lines = state.Verification?.OutputTail ?? [];
        return string.Join('\n', lines.TakeLast(FailureTailLines));
    }
}
