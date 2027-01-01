using System.Text;
using System.Text.Json;
using Capataz.Core.Approvals;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Telemetry;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Orchestration;

/// <summary>
/// Runs one task end to end: worktree → worker (edits only) → commit → verify in a clean worktree → cleanup.
/// A read-only task stops after the worker: its answer is the result, and it runs in the repository's shared worktree
/// when that one is free. A change that fails its check may go back to the same worker, in the same worktree, before the
/// task ends (<see cref="RepairOptions.WarmAttempts"/>). A worker that goes mute is stopped as one whose provider refused to
/// go on: what it did is committed for the next one (<see cref="StuckDetectionOptions.MaxIdleSeconds"/>). So is one stopped
/// because a person asked to run the subtask again (<see cref="SubtaskRetryRegistry"/>). Every step is recorded as a durable event.
/// </summary>
public sealed class TaskOrchestrator(
    IEventStore store,
    TaskEventHub hub,
    WorkerRegistry workers,
    WorktreeManager worktrees,
    Verifier verifier,
    DataPaths paths,
    TimeProvider time,
    ILogger<TaskOrchestrator> logger,
    DependencySync dependencySync,
    SharedWorktreePool sharedWorktrees,
    IWorkerHealth health,
    IOptions<CapatazOptions> options,
    WorkerSteeringRegistry steeringRegistry,
    ToolCallRecorder recorder,
    JobMcp jobMcp,
    McpApprovalBroker approvals,
    IWorkspaceStore workspaces,
    WorkerQuestionBroker questions,
    SubtaskRetryRegistry retries)
{
    /// <summary>
    /// Shortest time limit a run restarted by a correction gets, even when the task's limit is almost used up; with less
    /// than this left, a failed check gets no warm repair round.
    /// </summary>
    private static readonly TimeSpan MinRestartLimit = TimeSpan.FromSeconds(30);

    public async Task RunAsync(string taskId, CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        var state = TaskProjection.Fold(await store.ReadAsync(taskId, 0, CancellationToken.None).ConfigureAwait(false));
        if (state is null || state.IsTerminal)
            return;

        using var span = CapatazTelemetry.StartTask(state);
        var worktreePath = paths.TaskWorktree(taskId);
        using var standalone = state.JobId is null && options.Value.FreeCalls.Active
            ? new Capataz.Core.Budget.FreeCallScope(paths.Root, taskId, options.Value.FreeCalls, time,
                reason => logger.LogInformation("Free task {TaskId} stopped: {Reason}", taskId, reason))
            : null;
        using var freeContext = Capataz.Core.Budget.FreeCallScope.EnterTask(state.JobId ?? taskId, state.SubtaskId ?? taskId);
        using var quotaCancellation = freeContext is null ? null : CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, Capataz.Core.Budget.FreeCallScope.Current!.Token);
        cancellationToken = quotaCancellation?.Token ?? cancellationToken;
        using var privacy = Privacy.DataScope.Enter(options?.Value ?? new CapatazOptions(), state.RepoPath, state.JobId is not { } owner ? null
            : sent => store.AppendAsync(owner, JobEventTypes.DataSent, sent, new EventScope(owner, state.SubtaskId), CancellationToken.None));
        var originals = new LinkedOriginals();
        var progress = new Progress();
        Terminal terminal;
        try
        {
            terminal = await ExecuteAsync(state, worktreePath, originals, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (shutdownToken.IsCancellationRequested)
            {
                terminal = Failed("interrupted (server shutting down)");
            }
            else if (state is { JobId: { } job, SubtaskId: { } subtask } && retries.Peek(job, subtask) is { } retry)
            {
                // Not a cancel: the subtask goes on with the next attempt, from what this one leaves on the branch.
                if (!retry.FromScratch)
                    await KeepForRetryAsync(state, worktreePath, progress).ConfigureAwait(false);
                terminal = Failed(SubtaskRetryRegistry.Reason);
            }
            else
            {
                terminal = new Terminal(EventTypes.TaskCancelled, new TaskCancelled("Cancelled by request."));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {TaskId} failed", taskId);
            terminal = Failed($"Unexpected error: {ex.Message}");
        }

        // Whatever the run ended as: a file of the user's folder was written through its link.
        if (originals.Damage() is { } damage)
        {
            logger.LogError("Task {TaskId}: {Damage}", taskId, damage);
            terminal = terminal.Type == EventTypes.TaskCancelled ? new Terminal(EventTypes.TaskCancelled, new TaskCancelled(damage)) : Failed(damage);
        }

        // Clean up before the terminal event, so "finished" always means "worktree removed".
        if (Directory.Exists(worktreePath))
        {
            try
            {
                // The branch is kept; only the working copy goes away.
                await worktrees.RemoveWorktreeAsync(state.RepoPath, worktreePath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove worktree {Path}", worktreePath);
            }
        }

        // A job's subtask cancelled by request holds no finished work (a resumed job deletes its branch anyway), so the
        // branch goes too instead of lingering as an orphan capataz/* branch. An interrupted subtask (shutdown) keeps it,
        // and so does a standalone task (/tasks), whose branch is the user's to inspect.
        if (terminal.Type == EventTypes.TaskCancelled && state.JobId is not null && !string.IsNullOrWhiteSpace(state.Branch))
        {
            try
            {
                if (await worktrees.BranchExistsAsync(state.RepoPath, state.Branch, CancellationToken.None).ConfigureAwait(false))
                    await worktrees.DeleteBranchAsync(state.RepoPath, state.Branch, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete the branch {Branch} of the cancelled task {TaskId}", state.Branch, taskId);
            }
        }

        CapatazTelemetry.FinishTask(span, terminal.Type, terminal.Payload switch
        {
            TaskFailed f => f.Reason,
            TaskCancelled c => c.Reason,
            _ => null,
        });
        await AppendAsync(taskId, terminal.Type, terminal.Payload).ConfigureAwait(false);
    }

    private sealed record Terminal(string Type, object Payload);

    /// <summary>How far a run got, for the one that ends it from outside.</summary>
    private sealed class Progress
    {
        /// <summary>Commit the worker started from; null while there is no work of it to keep.</summary>
        public string? GuardBase { get; set; }
    }

    /// <summary>One run of the worker; <paramref name="StuckReason"/> is why the stuck, silence or trajectory rule stopped it.</summary>
    private sealed record WorkerRun(WorkerResult Result, string? StuckReason);

    /// <summary>A command that ran and rejected the commit, with the end of its output.</summary>
    private sealed record FailedCheck(string Command, IReadOnlyList<string> Tail);

    /// <summary>
    /// What a run of the worker left. <paramref name="Terminal"/> ends the task if no other round follows;
    /// <paramref name="Commit"/> is null when the run delivered nothing, else its files are those of every round so far;
    /// <paramref name="Failure"/> is set when another round could fix what the check showed;
    /// <paramref name="GaveUp"/> when the worker ended well without changing anything or saying why.
    /// </summary>
    private sealed record Delivery(
        Terminal Terminal, CommitInfo? Commit = null, IReadOnlyList<string>? SyncedFiles = null, FailedCheck? Failure = null,
        bool GaveUp = false);

    /// <summary>The sessions the rounds of a task kept; the worker forgets them when the task ends.</summary>
    private sealed class TaskSessions(IResumableWorker? worker) : IDisposable
    {
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

        public void Add(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id))
                _ids.Add(id);
        }

        public void Dispose()
        {
            foreach (var id in _ids)
                worker?.ForgetSession(id);
        }
    }

    private static Terminal Failed(string reason) => new(EventTypes.TaskFailed, new TaskFailed(reason, FailureCategoryClassifier.Classify(reason)));

    /// <summary>
    /// The task's model and effort; a worker that can continue a conversation also gets the job as its session, so
    /// later runs of the job in the same worktree reuse the provider's cache.
    /// </summary>
    public static WorkerSettings? SettingsFor(IWorker worker, TaskState state)
    {
        var session = worker is CodexWorker { ReusesThreads: true } ? WorkerValues.Clean(state.JobId) : null;
        return state.Model is null && state.Effort is null && session is null
            ? null
            : new WorkerSettings(state.Model, state.Effort, session);
    }

    /// <summary>The compile check of <see cref="WorkerSettings.CompileCheck"/>, as the text the model reads.</summary>
    private async Task<string> CompileForAsync(TaskState state, string worktreePath, CancellationToken ct)
    {
        const int maxChars = 4_000;
        var check = await SubtaskCompileCheck.CheckAsync(new GitClient(), worktrees, verifier, paths, state, worktreePath, ct).ConfigureAwait(false);
        if (check.Passed)
            return check.Tool == FastCompileCheck.None ? "compile: nothing you changed compiles" : "compile: ok";
        var errors = string.Join('\n', check.Diagnostics);
        return $"{FreeHttpWorker.CompileFailed}\n{(errors.Length <= maxChars ? errors : errors[^maxChars..])}";
    }

    private async Task<Terminal> ExecuteAsync(
        TaskState state, string worktreePath, LinkedOriginals originals, Progress progress, CancellationToken cancellationToken)
    {
        var taskId = state.Id;
        var branch = state.Branch;
        var timeout = TimeSpan.FromSeconds(state.TimeoutSeconds);

        cancellationToken.ThrowIfCancellationRequested();
        var worker = workers.Find(state.Worker);
        if (worker is null)
            return Failed($"Unknown worker '{state.Worker}'.");
        if (Privacy.DataScope.Refusal(worker.Name, state.Model) is { } notAllowed)
            return Failed(notAllowed);

        // Released on return, so a finished task has already freed the shared worktree. It gets no branch and stays.
        await using var shared = await TryAcquireSharedWorktreeAsync(state, cancellationToken).ConfigureAwait(false);
        if (shared is not null)
            worktreePath = shared.Path;
        else if (state.ContinuesBranch)
            await worktrees.CreateWorktreeOnBranchAsync(state.RepoPath, worktreePath, branch, cancellationToken).ConfigureAwait(false);
        else
            await worktrees.CreateBranchWorktreeAsync(state.RepoPath, worktreePath, branch, state.BaseCommit, cancellationToken).ConfigureAwait(false);

        // With the work of a worker that stopped on the branch, the dependencies are merged aside, so that the guards and the
        // files of the task are counted from what that worker started from.
        var inheritedHead = state.ContinuesBranch
            ? await worktrees.ResolveCommitAsync(worktreePath, "HEAD", cancellationToken).ConfigureAwait(false)
            : null;
        string? headCommit = null;
        IReadOnlyList<string>? mergedBranches = null;
        if (state.MergeBranches.Count > 0)
        {
            var filesOf = await FilesOfBranchesAsync(state).ConfigureAwait(false);
            var merge = inheritedHead is null
                ? await worktrees.MergeAsync(worktreePath, state.MergeBranches, cancellationToken, filesOf).ConfigureAwait(false)
                : await MergeAsideAsync(state, filesOf, cancellationToken).ConfigureAwait(false);
            if (!merge.Succeeded)
                return Failed($"merge conflict with {merge.ConflictBranch}: {string.Join(", ", merge.ConflictFiles)}");
            headCommit = merge.HeadCommit;
            mergedBranches = state.MergeBranches;
        }
        await AppendAsync(taskId, EventTypes.WorktreeCreated,
            new WorktreeCreated(worktreePath, branch, state.BaseCommit, headCommit, mergedBranches)).ConfigureAwait(false);

        RepoConfig? repoConfig = null;
        WorktreeEnvironment? opened = null;
        if (shared is null && !WorkerPrompts.IsReadOnly(state.Prompt))
        {
            // A folder without git keeps its large files out of the commits, so the worktree does not have them yet.
            WorktreeAssets.SyncAdoptedForWriting(
                state.RepoPath, worktreePath, options?.Value.PlainFolders ?? new PlainFolderOptions(), originals, cancellationToken);
            var job = await JobOfAsync(state).ConfigureAwait(false);
            WorkspaceAttachments.CopyInto(worktreePath, await WorkspaceAttachments.ListAsync(
                workspaces, paths, job?.WorkspaceId, cancellationToken, job?.Kind, job?.RepoPath, job?.BaseCommit, logger).ConfigureAwait(false));
            RemotionEngine.GiveLook(state.Prompt, worktreePath);
            try
            {
                repoConfig = RepoConfig.Load(state.RepoPath);
                opened = WorktreeEnvironment.Open(worktreePath, repoConfig, problem =>
                {
                    logger.LogWarning("Task {TaskId}: {Problem}", taskId, problem);
                    return ValueTask.CompletedTask;
                });
            }
            catch (InvalidDataException ex)
            {
                return Failed(ex.Message);
            }
        }
        // Until the task ends: the commands of the worker and the checks in its worktree use the same values.
        await using var environment = opened;
        var taskPrompt = environment?.Note() is { } ownValues ? $"{state.Prompt}\n\n{ownValues}\n" : state.Prompt;
        if (shared is null && !WorkerPrompts.IsReadOnly(state.Prompt))
        {
            if (WorktreeSetup.HasWork(repoConfig, forVerify: false))
            {
                // Links only when what the task declares is known.
                var declared = await DeclaredFilesAsync(state).ConfigureAwait(false);
                var setup = await WorktreeSetup.RunAsync(
                    state.RepoPath, worktreePath, repoConfig!.CopyFiles, repoConfig.SetupCommand,
                    repoConfig.SetupTimeoutSeconds, time, cancellationToken, repoConfig.CopyDirectories,
                    repoConfig.LinkDirectories ?? [], link: declared is not null, declaredFiles: declared).ConfigureAwait(false);
                await AppendAsync(taskId, EventTypes.WorktreeSetup,
                    new WorktreeSetupFinished(setup.CopiedFiles, setup.Command, setup.Succeeded, setup.DurationMs, setup.Error, setup.Directories)).ConfigureAwait(false);
                if (!setup.Succeeded)
                    return Failed($"worktree setup failed: {setup.Error}");
            }
            await worktrees.RecordIgnoredAsync(worktreePath, cancellationToken).ConfigureAwait(false);
        }

        var readOnly = WorkerPrompts.IsReadOnly(state.Prompt);
        if (!readOnly && shared is null && Capataz.Core.Budget.FreeCallScope.Current is { Enforcing: true } calls)
        {
            calls.Worktree = worktreePath;
            await calls.RestoreChangesAsync(worktreePath, cancellationToken).ConfigureAwait(false);
        }
        var repair = options?.Value.Repair ?? new RepairOptions();
        var checkCommand = repair.WarmCompileCheck ? WorkerValues.Clean(state.CheckCommand) : null;
        var warmAttempts = readOnly || (string.IsNullOrWhiteSpace(state.TestCommand) && checkCommand is null)
            ? 0
            : Math.Max(0, repair.WarmAttempts);

        var maxNudges = readOnly ? 0 : Math.Max(0, options?.Value.Trajectory.MaxNoChangeNudges ?? 0);

        var settings = SettingsFor(worker, state);
        if (state.KeepSession && worker is IResumableWorker memberWorker)
        {
            var memberSettings = (settings ?? new WorkerSettings()) with
            {
                ResumeSession = state.ResumeSession, KeepSession = true,
                Session = state.MemberId is null ? settings?.Session : $"{state.JobId}:{state.MemberId}",
            };
            if (memberWorker.CanResume(memberSettings)) settings = memberSettings;
        }
        var tools = readOnly ? JobTools.Unrestricted : await jobMcp.ToolsAsync(state.JobId, worker.Name, state.SubtaskId, cancellationToken).ConfigureAwait(false);
        await ReportSkippedAsync(state.JobId, worker.Name, tools).ConfigureAwait(false);
        // Valid only until the task ends. The time the user takes to answer counts against the limit of the run.
        using var approvalRun = tools.Mcp.Servers.Any(s => !s.Trusted) ? approvals.Begin(state.JobId!) : null;
        if (approvalRun is not null && timeout.TotalSeconds < McpApprovalBroker.RunTimeoutSeconds)
            timeout = TimeSpan.FromSeconds(McpApprovalBroker.RunTimeoutSeconds);
        if (tools.Commands is not null || tools.Mcp.Servers.Count > 0)
            settings = (settings ?? new WorkerSettings()) with
            {
                Commands = tools.Commands,
                McpServers = tools.Mcp.Servers.Count > 0 ? tools.Mcp.Servers : null,
                McpApproval = approvalRun is null ? null : approvals.EndpointFor(approvalRun, state.JobId!, options.Value.Port),
            };
        if (worker is FreeHttpWorker && !readOnly)
            settings = (settings ?? new WorkerSettings()) with { CompileCheck = token => CompileForAsync(state, worktreePath, token) };
        var keepsSession = settings?.KeepSession == true;
        using var sessions = new TaskSessions(worker as IResumableWorker);
        // Kept for a warm round, to send back a worker that changed nothing and, by the workers that need it, to take a
        // correction without starting over.
        if (worker is IResumableWorker resumable && (warmAttempts > 0 || maxNudges > 0 || (!readOnly && resumable.SteersOnlyKeptSessions)))
        {
            var kept = (settings ?? new WorkerSettings()) with { KeepSession = true };
            keepsSession = resumable.CanResume(kept);
            if (keepsSession)
                settings = kept;
        }

        // A worker that may ask its caller waits for the answer: that time does not come out of its own limit.
        var workerTimeout = timeout;
        // It may ask only when it got the server it asks through, which a run nobody would answer does not get.
        if (options?.Value.WorkerQuestions is { Enabled: true } asking
            && tools.Mcp.Servers.Any(s => s.Name == McpAccess.CapatazServer && s.Env?.ContainsKey(McpAccess.CannotAskVariable) != true))
            workerTimeout += TimeSpan.FromSeconds(asking.TimeoutSeconds);

        // What the worker started from is the merged head when dependencies were merged, else the base commit.
        var guardBase = headCommit ?? state.BaseCommit;
        var inherited = inheritedHead is null
            ? null
            : new CommitInfo(inheritedHead, await worktrees.ChangedFilesAsync(
                state.RepoPath, guardBase, inheritedHead, cancellationToken).ConfigureAwait(false));
        if (!readOnly)
            progress.GuardBase = guardBase;
        var corrections = new List<string>();
        // Time the worker used, over every round; the checks have their own limit.
        var workerClock = new System.Diagnostics.Stopwatch();

        if (await Privacy.DataScope.PassAsync(options?.Value, worker.Name, state.Model ?? (worker as IWorkerDefaults)?.DefaultModel)
            .ConfigureAwait(false) is { } refusal)
            return Failed(refusal);
        async Task<WorkerRun> RunRoundAsync(string prompt, WorkerSettings? roundSettings)
        {
            var limit = workerClock.Elapsed == TimeSpan.Zero ? workerTimeout : Max(workerTimeout - workerClock.Elapsed, MinRestartLimit);
            workerClock.Start();
            try
            {
                return await RunWorkerAsync(
                    state, worker, worktreePath, prompt, limit, roundSettings, corrections,
                    keepsSession && !state.KeepSession ? sessions.Add : null, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                workerClock.Stop();
            }
        }

        bool CanRepairWarm(int attempt, WorkerRun last) =>
            attempt <= warmAttempts && !last.Result.StepLimitHit && workerTimeout - workerClock.Elapsed >= MinRestartLimit;

        var run = await RunRoundAsync(taskPrompt, settings).ConfigureAwait(false);
        if (settings?.ResumeSession is not null && run.Result.SessionUnusable)
            run = await RunRoundAsync(taskPrompt, settings with { ResumeSession = null }).ConfigureAwait(false);
        // The compile check only decides on a warm round: without one to give, it does not run.
        var delivery = await DeliverAsync(
            state, run, worktreePath, guardBase, inherited, repoConfig, CanRepairWarm(1, run) ? checkCommand : null, timeout, null,
            cancellationToken).ConfigureAwait(false);

        // A worker that stops without doing the task still has everything it read in its session: it is asked to finish there.
        var nudges = 0;
        while (delivery.GaveUp && nudges < maxNudges && keepsSession && WorkerValues.Clean(run.Result.SessionId) is { } idle
            && workerTimeout - workerClock.Elapsed >= MinRestartLimit)
        {
            nudges++;
            await AppendAsync(taskId, EventTypes.WorkerNudged,
                new WorkerNudged(NudgeRules.NoChanges, WorkerPrompts.NoChangeNudge, true)).ConfigureAwait(false);
            WorkerRun next;
            try
            {
                next = await RunRoundAsync(WarmRepairPrompt.NoChanges(), settings! with { ResumeSession = idle }).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Task {TaskId}: could not send back the worker that changed nothing", taskId);
                break;
            }
            if (next.Result.SessionUnusable)
                break;
            run = next;
            delivery = await DeliverAsync(
                state, run, worktreePath, guardBase, inherited, repoConfig, CanRepairWarm(1, run) ? checkCommand : null, timeout, null,
                cancellationToken).ConfigureAwait(false);
        }
        if (delivery.GaveUp && maxNudges > 0 && nudges == maxNudges)
        {
            var last = WorkerStatus.Parse(run.Result.FinalMessage).Message;
            return Failed($"{WorkerFailures.NoChangesConfirmed}: worker finished without changing any file, also after being sent back {nudges} time(s)"
                + (string.IsNullOrWhiteSpace(last) ? "." : $": {Summarize(last)}"));
        }

        for (var attempt = 1; delivery.Failure is { } failure && CanRepairWarm(attempt, run); attempt++)
        {
            await AppendAsync(taskId, EventTypes.WarmRepairStarted,
                new WarmRepairStarted(attempt, failure.Command, failure.Tail)).ConfigureAwait(false);

            var request = WorkerSteering.WithCorrections(state.Prompt, corrections);
            WorkerRun next;
            try
            {
                var session = keepsSession ? WorkerValues.Clean(run.Result.SessionId) : null;
                next = await RunRoundAsync(
                    WarmRepairPrompt.Build(request, failure.Tail, resumed: session is not null),
                    session is null ? settings : settings! with { ResumeSession = session }).ConfigureAwait(false);
                // The session was gone before the worker began: the same round starts over with the whole request.
                if (session is not null && next.Result.SessionUnusable)
                    next = await RunRoundAsync(WarmRepairPrompt.Build(request, failure.Tail, resumed: false), settings).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The earlier round's commit is still what the task delivers.
                logger.LogWarning(ex, "Task {TaskId}: the warm repair round failed", taskId);
                break;
            }

            var repaired = await DeliverAsync(
                state, next, worktreePath, guardBase, inherited, repoConfig, checkCommand, timeout, delivery, cancellationToken).ConfigureAwait(false);
            // A round that delivered nothing (no change, timeout, refusal) leaves the task as the earlier one did.
            if (repaired.Commit is null)
                break;
            (run, delivery) = (next, repaired);
        }
        return delivery.Terminal;
    }

    /// <summary>
    /// The merge the inherited work was committed on, made again in a worktree of its own: the branch of the task never leaves
    /// that work, so a crash in the middle does not lose it.
    /// </summary>
    private async Task<MergeResult> MergeAsideAsync(
        TaskState state, Func<string, IReadOnlyList<string>?>? filesOf, CancellationToken cancellationToken)
    {
        var aside = paths.VerifyWorktree(state.Id);
        try
        {
            await worktrees.CreateDetachedWorktreeAsync(state.RepoPath, aside, state.BaseCommit, cancellationToken).ConfigureAwait(false);
            return await worktrees.MergeAsync(aside, state.MergeBranches, cancellationToken, filesOf).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await worktrees.RemoveWorktreeAsync(state.RepoPath, aside, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove worktree {Path}", aside);
            }
        }
    }

    private async Task ReportSkippedAsync(string? jobId, string worker, JobTools tools)
    {
        foreach (var (servers, reason) in new[]
        {
            (tools.Networked, "worker_has_network"), (tools.Mcp.Unsupported, "needs_approval"), (tools.Mcp.Unreachable, "unreachable"),
        })
        {
            if (servers.Count > 0)
                await store.AppendAsync(jobId!, JobEventTypes.McpSkipped, new McpSkipped(worker, servers, reason),
                    new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs the worker once on <paramref name="basePrompt"/>, restarting it when a correction asks, and records the start,
    /// the result and the worker's health. <paramref name="corrections"/> gets every correction sent meanwhile;
    /// <paramref name="onSession"/>, the session of each run as soon as it returns, so a task cancelled right after still forgets it.
    /// </summary>
    private async Task<WorkerRun> RunWorkerAsync(
        TaskState state, IWorker worker, string worktreePath, string basePrompt, TimeSpan timeout, WorkerSettings? settings,
        List<string> corrections, Action<string?>? onSession, CancellationToken cancellationToken)
    {
        var taskId = state.Id;
        // A worker that only reads is not watched.
        var checkout = WorkerPrompts.IsReadOnly(state.Prompt)
            ? null
            : await CheckoutWatch.TakeAsync(state.RepoPath, cancellationToken).ConfigureAwait(false);
        await AppendAsync(taskId, EventTypes.WorkerStarted, new WorkerStarted(worker.Name, WorkerValues.Clean(state.Model) ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultModel),
            WorkerValues.Clean(state.Effort) ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultEffort))).ConfigureAwait(false);
        WorkerResult result;
        var activities = new WorkerActivityParser(completedOnly: true);
        var stuckOptions = options?.Value.StuckDetection ?? new StuckDetectionOptions();
        // A run that waits for the user's approval is silent, not stuck.
        if (settings?.McpApproval is not null && stuckOptions.MaxIdleSeconds > 0)
            stuckOptions = new StuckDetectionOptions
            {
                Enabled = stuckOptions.Enabled,
                RepeatToolThreshold = stuckOptions.RepeatToolThreshold,
                RepeatOutputThreshold = stuckOptions.RepeatOutputThreshold,
                PingPongWindow = stuckOptions.PingPongWindow,
                MaxIdleSeconds = stuckOptions.MaxIdleSeconds + (int)McpApprovalBroker.WaitLimit.TotalSeconds,
            };
        var detector = stuckOptions.Enabled ? new StuckDetector(stuckOptions, time) : null;
        var notices = new System.Collections.Concurrent.ConcurrentQueue<TrajectoryNudge>();
        var trajectory = new TrajectoryTracker(options?.Value.Trajectory, WorkerPrompts.IsReadOnly(state.Prompt), time, notices.Enqueue);
        using var stuckCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ToolCallRun? current = null;
        // Waiting for a tool or for the answer to a question is silence, not a stuck run.
        bool IsBusy() => Volatile.Read(ref current)?.IsToolRunning == true
            || (state.JobId is { } job && state.SubtaskId is { } subtask && questions.IsWaiting(job, subtask));
        // A correction (/corrigir) goes to the worker's running session when the worker accepts it; otherwise the run is
        // cancelled and starts again in the same worktree, keeping its changes, with the corrections added to the prompt.
        var steering = steeringRegistry?.Open(taskId);
        if (steering is not null)
            settings = (settings ?? new WorkerSettings()) with { Steering = steering };
        var runClock = System.Diagnostics.Stopwatch.StartNew();
        WorkerResult? earlier = null;
        var watch = detector is null
            ? null
            : new SilenceWatch(detector, time, IsBusy, since => TellSilenceAsync(taskId, since), stuckCts);
        try
        {
            await using var log = new WorkerLog(paths.WorkerLog(taskId), paths.WorkerStderrLog(taskId));
            var limit = timeout;
            while (true)
            {
                using var runCts = CancellationTokenSource.CreateLinkedTokenSource(stuckCts.Token);
                var prompt = steering is null ? basePrompt : WorkerSteering.WithCorrections(basePrompt, steering.BeginRun(runCts));
                // One recorded run per execution of the worker, restarts included; Dispose closes what stayed running.
                using var calls = recorder?.Begin(state.JobId, taskId, state.SubtaskId, ToolCallSource.Worker, worker.Name);
                Volatile.Write(ref current, calls);
                detector?.Touch();
                try
                {
                    result = await worker.RunAsync(
                        worktreePath,
                        prompt,
                        limit,
                        async line =>
                        {
                            detector?.Observe(line);
                            await log.WriteAsync(line).ConfigureAwait(false);
                            PublishOutput(state, EventTypes.WorkerOutput, line);
                            // Live quota/rate-limit signals (Claude api_retry, Codex rate limits) open the circuit before the run ends.
                            QuotaSignalParser.Report(health, worker.Name, state.Model, line.Text);
                            if (line.Stream == OutputStream.StdOut)
                                calls?.Feed(line.Text);
                            string? tripped = null;
                            if (line.Stream == OutputStream.StdOut && activities.Feed(line.Text) is { } activity)
                            {
                                PublishActivity(state, activity);
                                tripped = detector?.FeedActivity(activity);
                                var early = trajectory.FeedActivity(activity);
                                if (line.Text.TrimStart().StartsWith('{'))
                                    trajectory.FeedLine(line.Text);
                                tripped ??= early;
                            }
                            else if (line.Stream == OutputStream.StdErr || !line.Text.TrimStart().StartsWith('{'))
                            {
                                tripped = detector?.FeedLine(line.Text);
                            }
                            else
                            {
                                trajectory.FeedLine(line.Text);
                            }
                            // Only a worker that takes it in its session hears it: a notice never restarts a run.
                            while (tripped is null && notices.TryDequeue(out var notice))
                                await AppendAsync(taskId, EventTypes.WorkerNudged, new WorkerNudged(
                                    notice.Rule, notice.Text, steering?.Nudge(notice.Text) is not null)).ConfigureAwait(false);
                            if ((tripped ?? trajectory.TriggeredReason) is not null)
                                try { stuckCts.Cancel(); } catch (ObjectDisposedException) { }
                        },
                        runCts.Token,
                        settings).ConfigureAwait(false);
                    onSession?.Invoke(result.SessionId);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                    && (detector?.TriggeredReason is not null || trajectory.TriggeredReason is not null))
                {
                    result = new WorkerResult(-1, null, null, TimedOut: false, Cancelled: true, TimeSpan.Zero);
                }
                catch (OperationCanceledException) when (!stuckCts.IsCancellationRequested && runCts.IsCancellationRequested)
                {
                    // Cancelled by a correction: the run starts again below.
                    result = new WorkerResult(-1, null, null, TimedOut: false, Cancelled: true, TimeSpan.Zero);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    health?.RecordFailure(worker.Name, $"worker error: {ex.Message}", state.Model);
                    throw;
                }

                if (steering is null || !steering.EndRun() || stuckCts.IsCancellationRequested)
                    break;
                // The work of the interrupted run stays in the worktree: nothing is reset before the next run.
                earlier = Accumulate(earlier, result);
                limit = Max(timeout - runClock.Elapsed, MinRestartLimit);
                logger.LogInformation("Task {TaskId}: worker restarted with a correction", taskId);
            }
        }
        finally
        {
            // Before the result is read and recorded: nothing about the silence of a run comes after its end.
            if (watch is not null)
                await watch.DisposeAsync().ConfigureAwait(false);
            if (steering is not null)
            {
                steeringRegistry!.Close(taskId, steering);
                corrections.AddRange(steering.All);
            }
            // Also after a run that failed or timed out; not after a cancel.
            if (!cancellationToken.IsCancellationRequested)
                await ReportCheckoutAsync(state, worker.Name, checkout, cancellationToken).ConfigureAwait(false);
        }
        if (earlier is not null)
            result = Accumulate(earlier, result);

        var stuckReason = !cancellationToken.IsCancellationRequested ? detector?.TriggeredReason ?? trajectory.TriggeredReason : null;
        var trajectorySummary = trajectory.Summary();
        if (stuckReason is not null)
            health?.RecordFailure(worker.Name, StuckDetector.IsSilence(stuckReason) ? stuckReason : WorkerFailures.Stuck, state.Model);
        else if (result.TimedOut)
            health?.RecordFailure(worker.Name, "worker timed out", state.Model);
        else if (result.FailureReason is not null)
            health?.RecordFailure(worker.Name, result.FailureReason, state.Model);
        else if (!result.Cancelled && result.ExitCode != 0)
        {
            var detail = result.ErrorTail ?? result.FinalMessage;
            var failureClass = FailureClassifier.Classify(detail).Class;
            // Quota exhaustion belongs to the account, not the model, but it must still open the quota circuit.
            if (FailureClassifier.PunishesHealth(failureClass) || failureClass == FailureClass.QuotaExhausted)
                health?.RecordFailure(worker.Name, detail!, state.Model);
        }
        else if (!result.Cancelled && result.ExitCode == 0)
            health?.RecordSuccess(worker.Name, state.Model);

        await AppendAsync(taskId, EventTypes.WorkerFinished, new WorkerFinished(
            result.ExitCode,
            result.Tokens,
            (long)result.Duration.TotalMilliseconds,
            result.TimedOut,
            result.Cancelled,
            result.FinalMessage,
            result.EstimatedCostUsd,
            result.StepLimitHit,
            result.Quota,
            trajectorySummary, ApiCalls: result.ApiCalls)).ConfigureAwait(false);
        if (stuckReason is not null && detector?.TriggeredReason is null && trajectorySummary.Escalated)
            await AppendAsync(taskId, EventTypes.TrajectoryEscalated, new TrajectoryEscalated(stuckReason, trajectorySummary)).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return new WorkerRun(result, stuckReason);
    }

    /// <summary>
    /// Records what changed in the user's checkout since <paramref name="before"/>. Only a warning: it never ends a run.
    /// </summary>
    private async Task ReportCheckoutAsync(
        TaskState state, string worker, CheckoutSnapshot? before, CancellationToken cancellationToken)
    {
        if (before is null)
            return;
        try
        {
            if (await CheckoutWatch.TakeAsync(state.RepoPath, cancellationToken).ConfigureAwait(false) is { } after
                && CheckoutWatch.Changed(before, after) is { Count: > 0 } files)
            {
                await AppendAsync(state.Id, EventTypes.CheckoutChanged,
                    new CheckoutChanged(worker, [.. files.Take(20)], files.Count, state.SubtaskId)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Task {TaskId}: could not check the checkout", state.Id);
        }
    }

    /// <param name="since">The last sign of life of a worker that went silent; null when it is back.</param>
    private async Task TellSilenceAsync(string taskId, DateTimeOffset? since)
    {
        try
        {
            await (since is { } last
                ? AppendAsync(taskId, EventTypes.WorkerSilent, new WorkerSilent(last))
                : AppendAsync(taskId, EventTypes.WorkerResumed, new WorkerResumed())).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Only a notice: the run and its idle limit go on.
            logger.LogWarning(ex, "Task {TaskId}: could not record the silence of the worker", taskId);
        }
    }

    /// <summary>
    /// Turns a finished run into what the task delivers: commit, contract guard, dependency sync, test guard and check.
    /// </summary>
    /// <param name="guardBase">Commit the worker started from, the reference of the test guard.</param>
    /// <param name="inherited">The unfinished work of another worker the task continues, already on the branch; null for none.</param>
    /// <param name="checkCommand">Compile check of a task without a test command; it never rejects the task.</param>
    /// <param name="previous">The delivery of the round this run repairs; null for the first run.</param>
    private async Task<Delivery> DeliverAsync(
        TaskState state, WorkerRun round, string worktreePath, string guardBase, CommitInfo? inherited, RepoConfig? repoConfig,
        string? checkCommand, TimeSpan timeout, Delivery? previous, CancellationToken cancellationToken)
    {
        var taskId = state.Id;
        var result = round.Result;

        // The provider or the CLI stopped it halfway: what it did is kept for the worker that takes over.
        async Task<Delivery> StoppedHalfwayAsync(string reason)
        {
            CommitInfo? left = null;
            if (previous is null && !WorkerPrompts.IsReadOnly(state.Prompt) && (JobScheduler.IsProviderFailure(reason)
                || reason.StartsWith(WorkerFailures.Stuck, StringComparison.Ordinal)))
            {
                try
                {
                    left = await CommitPartialAsync(state, worktreePath, guardBase, inherited, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // A hook of the repository may refuse unfinished work: the failure is still the provider's.
                    logger.LogWarning(ex, "Task {TaskId}: could not commit the partial work of {Worker}", taskId, state.Worker);
                }
            }
            return new Delivery(Failed(reason), left);
        }

        if (StuckDetector.IsSilence(round.StuckReason))
            return await StoppedHalfwayAsync(round.StuckReason).ConfigureAwait(false);
        if (round.StuckReason is not null)
            return await StoppedHalfwayAsync($"{WorkerFailures.Stuck}: {round.StuckReason}").ConfigureAwait(false);
        if (result.LoopDetected && !cancellationToken.IsCancellationRequested)
            return await StoppedHalfwayAsync(result.FailureReason ?? WorkerFailures.Stuck).ConfigureAwait(false);
        if (result.TimedOut)
        {
            // In a warm round the earlier commit stands; half a fix is not added to it.
            if (previous is null && !WorkerPrompts.IsReadOnly(state.Prompt))
            {
                if (await CommitPartialAsync(state, worktreePath, guardBase, inherited, cancellationToken).ConfigureAwait(false) is { } partialCommit)
                {
                    return new Delivery(Failed(
                        $"{WorkerFailures.MaxSteps}: worker timed out after {state.TimeoutSeconds}s with partial changes ({partialCommit.Files.Count} file(s)); continuing from partial work."),
                        partialCommit);
                }
            }
            return new Delivery(Failed($"Worker timed out after {state.TimeoutSeconds}s; process tree killed."));
        }
        // The CLI ended its session on a denied permission: whatever it changed is not a result, and silence is not success.
        if (result.FailureReason is not null && WorkerFailures.IsPermissionDenial(result.FailureReason))
            return new Delivery(Failed($"{WorkerFailures.Denied}: {result.FailureReason}"));
        if ((result.FailureReason ?? ProviderRefusal(state, result)) is { } failureReason)
            return await StoppedHalfwayAsync(failureReason).ConfigureAwait(false);
        // Nothing to commit, sync or verify: whatever the worktree holds is discarded with it.
        if (WorkerPrompts.IsReadOnly(state.Prompt))
            return new Delivery(ReadOnlyOutcome(result));

        WorkspaceAttachments.CopyRequested(worktreePath);
        var commit = await worktrees.CommitAllAsync(worktreePath, CommitMessage(taskId, state.Title, state.Prompt, state.SubtaskId), cancellationToken).ConfigureAwait(false);
        var syncedFiles = previous?.SyncedFiles;
        var report = WorkerStatus.Parse(result.FinalMessage);
        // The worker that took over found nothing left to do: the work it was given is the delivery.
        var nothingLeft = commit is null && previous is null && inherited is not null
            && result.ExitCode == 0 && !result.StepLimitHit && !string.IsNullOrWhiteSpace(report.Message);
        if (nothingLeft)
            commit = inherited;
        else if (commit is not null && inherited is not null)
            commit = commit with { Files = Union(inherited.Files, commit.Files)! };
        // The contract belongs to one subtask: what another one did to it is undone before anything builds on the commit.
        if (commit is not null && state.ContractFiles.Count > 0 && !state.ContractOwner)
        {
            var contract = await InspectContractAsync(state, guardBase, commit.Commit, cancellationToken).ConfigureAwait(false);
            if (contract.Deleted.Count > 0)
            {
                var tampered = previous?.Commit is { } before ? commit with { Files = Union(before.Files, commit.Files)! } : commit;
                await AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(tampered.Commit, tampered.Files)).ConfigureAwait(false);
                return new Delivery(Failed($"contract tamper: deleted {string.Join(", ", contract.Deleted)}"), tampered, syncedFiles);
            }
            if (contract.Modified.Count > 0)
            {
                commit = await RestoreContractAsync(
                    state, worktreePath, guardBase, previous?.Commit?.Commit ?? guardBase, commit, contract.Modified,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        if (commit is not null && dependencySync is not null)
        {
            // The worker cannot run the package manager; regenerate lockfiles for changed manifests before verifying.
            var sync = await dependencySync.SyncAndCommitAsync(
                worktreePath, commit, line => { PublishOutput(state, EventTypes.WorkerOutput, line); return ValueTask.CompletedTask; },
                cancellationToken).ConfigureAwait(false);
            foreach (var run in sync.Runs)
            {
                await AppendAsync(taskId, EventTypes.DependenciesSynced, new DependenciesSynced(
                    run.Directory, run.Command, run.Succeeded, run.ExitCode, run.TimedOut, run.DurationMs, run.OutputTail)).ConfigureAwait(false);
            }
            commit = sync.Commit;
            syncedFiles = Union(syncedFiles, sync.SyncedFiles);
        }
        if (commit is null)
            return new Delivery(NoChangesOutcome(result, report), GaveUp: result is { ExitCode: 0, StepLimitHit: false, Cancelled: false }
                && (report.NoChange is null || string.IsNullOrWhiteSpace(report.Message)));
        // The files of a warm round join those of the rounds before: the task delivers them all.
        if (previous?.Commit is { } earlier)
            commit = commit with { Files = Union(earlier.Files, commit.Files)! };
        await AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(commit.Commit, commit.Files)).ConfigureAwait(false);

        // At the step limit the partial work is delivered with a warning, unless verification rejects it.
        var warning = result.StepLimitHit ? WorkerFailures.StepLimitWarning
            : nothingLeft && report.NoChange is { } whyNothing ? $"{WorkerFailures.NoChangesWarning}: {Summarize(whyNothing)}"
            : null;

        Delivery Ends(Terminal terminal, FailedCheck? failure = null) => new(terminal, commit, syncedFiles, failure);

        // No test command: the task is approved without verification. A compile check may still send the work back to
        // the worker, but never rejects it: the integration decides.
        var tested = !string.IsNullOrWhiteSpace(state.TestCommand);
        var command = tested ? state.TestCommand! : checkCommand;
        var unverified = new Terminal(EventTypes.TaskCompleted, new TaskCompleted(true, false, warning, Partial: report.Partial));
        // What the architecture test of Capataz would only say at the end, known now without compiling.
        var layers = FastCompileCheck.CheckCoreLayerRules(worktreePath, commit.Files);
        var layerFailure = layers.Count == 0 ? null : new FailedCheck(FastCompileCheck.LayerRules, layers);
        var derived = !tested && command == FastCompileCheck.FromChanges;
        if (derived)
            command = FastCompileCheck.CommandFor(worktreePath, commit.Files);
        if (command is null)
            return Ends(unverified, layerFailure);

        // Test guard: a worker must not pass by editing, deleting or skipping the tests that already existed, nor by
        // touching CI configuration or a lockfile on its own (the lockfiles the dependency sync wrote are exempt).
        TestOverlay? overlay = null;
        IReadOnlyList<string> modifiedTests = [];
        var testGuard = options?.Value.TestGuard ?? true;
        var protectOptions = options?.Value.ProtectedFiles ?? new ProtectedFilesOptions();
        var protect = protectOptions.Ci || protectOptions.Lockfiles
            ? ProtectedFiles.For(protectOptions, await RequestPromptAsync(state).ConfigureAwait(false), syncedFiles)
            : null;
        if (testGuard || protect is not null)
        {
            var guard = await TestGuard.InspectAsync(
                worktrees, state.RepoPath, guardBase, commit.Commit,
                testGuard ? Jobs.TestFilePatterns.Matcher(repoConfig?.TestFilePatterns) : _ => false, cancellationToken,
                protect, (await JobOfAsync(state).ConfigureAwait(false))?.TestsMayChange).ConfigureAwait(false);
            overlay = guard.Overlay(guardBase);
            modifiedTests = [.. guard.ModifiedTests, .. guard.DeletedTests];
            // Without a test command, what the first run did to the tests is judged at the integration, as is the rest.
            if (!tested && previous is null && guard.Tampered)
                return Ends(unverified);
            // The compile check restores nothing: it builds the commit as it is.
            if (guard.Tampered || (tested && overlay is not null))
            {
                await AppendAsync(taskId, EventTypes.TestsGuarded, new TestsGuarded(
                    overlay?.RestorePaths ?? Array.Empty<string>(),
                    guard.Findings.Select(f => $"{f.File}: {f.Kind}: {f.Line}").ToList())).ConfigureAwait(false);
            }
            // No tests run: the failure goes straight to the repair.
            if (guard.Tampered)
                return Ends(Failed(TestGuard.Describe(guard)));
        }

        // Documentation does not change what a plain dotnet build or test does. The diff is from the base, not from the
        // last commit, so merged dependencies and commits the worker made itself count too.
        if ((overlay is null || !tested) && Jobs.JobVerifier.IsPlainDotnetCommand(command)
            && Jobs.JobVerifier.IsDocsOnlyChange(await worktrees.ChangedFilesAsync(
                state.RepoPath, state.BaseCommit, commit.Commit, cancellationToken).ConfigureAwait(false)))
        {
            if (!tested)
                return Ends(unverified);
            await AppendAsync(taskId, EventTypes.VerifyStarted, new VerifyStarted(command, commit.Commit)).ConfigureAwait(false);
            await AppendAsync(taskId, EventTypes.VerifyFinished, new VerifyFinished(
                true, 0, false, 0, [$"Skipped '{command}': docs-only change."])).ConfigureAwait(false);
            return Ends(new Terminal(EventTypes.TaskCompleted, new TaskCompleted(true, true, warning, Partial: report.Partial)));
        }

        if (!tested)
        {
            var (check, _) = await VerifyAsync(state, command, commit.Commit, timeout, null, cancellationToken).ConfigureAwait(false);
            return Ends(unverified, (derived && !FastCompileCheck.SaysTheCodeIsWrong(check) ? null : FixableFailure(command, check)) ?? layerFailure);
        }

        // Fast gate: only this subtask's tests run here; integration and repairs run the complete command.
        // Existing tests the worker touched are restored from the base, so they do not narrow the gate.
        IReadOnlyList<string> gateFiles = modifiedTests.Count == 0
            ? commit.Files
            : commit.Files.Where(f => !modifiedTests.Contains(f, StringComparer.Ordinal)).ToList();
        var narrowed = options?.Value.FastGate == true ? TestImpact.Narrow(command, gateFiles) : null;
        var ran = narrowed ?? command;
        var (verification, testsRan) = await VerifyAsync(state, ran, commit.Commit, timeout, overlay, cancellationToken).ConfigureAwait(false);
        // The filter matched no test, so the pass says nothing: the complete command decides.
        if (narrowed is not null && verification.Passed && !testsRan)
        {
            ran = command;
            (verification, _) = await VerifyAsync(state, ran, commit.Commit, timeout, overlay, cancellationToken).ConfigureAwait(false);
        }
        var passed = verification.Passed;
        // A rejected partial work stays on the branch, so a repair can continue from it.
        if (!passed && result.StepLimitHit)
            return Ends(StepLimitFailure(report.Message));
        return Ends(
            new Terminal(EventTypes.TaskCompleted, new TaskCompleted(passed, true, warning, Partial: passed ? report.Partial : null)),
            FixableFailure(ran, verification) ?? layerFailure);
    }

    /// <summary>
    /// Why a change task ended when its worker only says by the exit code and its last text that the provider refused to go on
    /// (quota, rate limit or login); null when it was something else. A run at its step limit ended by that limit.
    /// </summary>
    private static string? ProviderRefusal(TaskState state, WorkerResult result)
    {
        if (result.Cancelled || result.ExitCode == 0 || result.StepLimitHit || WorkerPrompts.IsReadOnly(state.Prompt))
            return null;
        var detail = result.ErrorTail ?? result.FinalMessage;
        return FailureClassifier.Classify(detail).Class
            is FailureClass.QuotaExhausted or FailureClass.RateLimited or FailureClass.ProviderAuthOrBilling
            ? $"Worker exited with code {result.ExitCode}: {detail}"
            : null;
    }

    /// <summary>
    /// Commits and records what an interrupted run left, on top of <paramref name="inherited"/>. Null when it left nothing.
    /// </summary>
    private async Task<CommitInfo?> CommitPartialAsync(
        TaskState state, string worktreePath, string guardBase, CommitInfo? inherited, CancellationToken cancellationToken,
        bool keepInherited = false)
    {
        WorkspaceAttachments.CopyRequested(worktreePath);
        var partial = await worktrees.CommitAllAsync(
            worktreePath, CommitMessage(state.Id, state.Title, state.Prompt, state.SubtaskId), cancellationToken).ConfigureAwait(false);
        if (partial is not null && inherited is not null)
            partial = partial with { Files = Union(inherited.Files, partial.Files)! };
        if (partial is null && keepInherited)
            partial = inherited;
        // Later work continues from it, so what it did to the contract is undone, deletions included.
        if (partial is not null && state.ContractFiles.Count > 0 && !state.ContractOwner)
        {
            var contract = await InspectContractAsync(state, guardBase, partial.Commit, cancellationToken).ConfigureAwait(false);
            if (contract is { Deleted.Count: > 0 } or { Modified.Count: > 0 })
            {
                partial = await RestoreContractAsync(
                    state, worktreePath, guardBase, guardBase, partial,
                    [.. contract.Deleted.Union(contract.Modified, StringComparer.Ordinal)],
                    cancellationToken).ConfigureAwait(false);
            }
        }
        if (partial is not null)
            await AppendAsync(state.Id, EventTypes.ChangesCommitted, new ChangesCommitted(partial.Commit, partial.Files)).ConfigureAwait(false);
        return partial;
    }

    /// <summary>
    /// Commits what the worker did until a person asked to run the subtask again, with what is already on the branch: the
    /// request may have come after a commit, during the check or a warm round.
    /// </summary>
    private async Task KeepForRetryAsync(TaskState state, string worktreePath, Progress progress)
    {
        if (progress.GuardBase is not { } guardBase)
            return;
        try
        {
            var head = await worktrees.ResolveCommitAsync(worktreePath, "HEAD", CancellationToken.None).ConfigureAwait(false);
            var committed = head is null || head == guardBase
                ? null
                : new CommitInfo(head, await worktrees.ChangedFilesAsync(
                    state.RepoPath, guardBase, head, CancellationToken.None).ConfigureAwait(false));
            await CommitPartialAsync(state, worktreePath, guardBase, committed, CancellationToken.None, keepInherited: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A hook of the repository may refuse unfinished work: the next attempt goes on without it.
            logger.LogWarning(ex, "Task {TaskId}: could not commit the partial work of {Worker}", state.Id, state.Worker);
        }
    }

    private Task<ContractGuardReport> InspectContractAsync(TaskState state, string guardBase, string commit, CancellationToken cancellationToken) =>
        ContractGuard.InspectAsync(
            worktrees, state.RepoPath, guardBase, commit, p => Jobs.ContractPlan.Matches(p, state.ContractFiles), cancellationToken);

    /// <summary>
    /// Brings <paramref name="touched"/> back to <paramref name="guardBase"/> (a file it did not have is deleted), commits
    /// and records it. Returns what the run delivers then; null when nothing differs from <paramref name="roundBase"/>.
    /// </summary>
    private async Task<CommitInfo?> RestoreContractAsync(
        TaskState state, string worktreePath, string guardBase, string roundBase, CommitInfo commit, IReadOnlyList<string> touched,
        CancellationToken cancellationToken)
    {
        var existing = await worktrees.RestoreFromCommitAsync(worktreePath, guardBase, touched, cancellationToken).ConfigureAwait(false);
        foreach (var added in touched.Except(existing, StringComparer.Ordinal))
        {
            var file = Path.Combine(worktreePath, added);
            if (File.Exists(file))
                File.Delete(file);
        }
        var restored = await worktrees.CommitAllAsync(worktreePath, "restore contract files", cancellationToken).ConfigureAwait(false);
        await AppendAsync(state.Id, EventTypes.ContractGuarded, new ContractGuarded(touched)).ConfigureAwait(false);
        var head = restored?.Commit ?? commit.Commit;
        var left = await worktrees.ChangedFilesAsync(state.RepoPath, roundBase, head, cancellationToken).ConfigureAwait(false);
        return left.Count == 0
            ? null
            : new CommitInfo(head, [.. commit.Files.Except(touched, StringComparer.Ordinal)]);
    }

    /// <summary>
    /// The failure to send back to the worker; null when the command passed, or when it did not get to judge the code
    /// (the dependency install failed, or the time ran out).
    /// </summary>
    private static FailedCheck? FixableFailure(string command, VerificationResult verification) =>
        verification.Passed || verification.TimedOut || verification.InstallFailed
            ? null
            : new FailedCheck(command, verification.OutputTail);

    /// <summary>How a change task whose worker touched no file ends.</summary>
    private static Terminal NoChangesOutcome(WorkerResult result, WorkerReport report)
    {
        // What stopped the run says more than the lack of changes it left.
        if (result.FailureReason is { } reason)
            return Failed(reason);
        if (result.StepLimitHit)
            return StepLimitFailure(report.Message);
        if (result.ExitCode != 0)
            return Failed(WithErrorTail($"Worker exited with code {result.ExitCode} without changing any file.", result));
        // The worker said why it changed nothing (a question, work already done, missing context): its message is
        // the answer, with nothing to repair or escalate.
        if (report.NoChange is { } why && !string.IsNullOrWhiteSpace(report.Message))
            return new Terminal(EventTypes.TaskCompleted,
                new TaskCompleted(true, false,
                    $"{(report.DoneOutside ? WorkerFailures.DoneOutsideWarning : WorkerFailures.NoChangesWarning)}: {Summarize(why)}",
                    NoChanges: true, DoneOutside: report.DoneOutside));
        // A change task that touched nothing without saying why failed, even with a message: it goes to the
        // no_changes repair.
        return string.IsNullOrWhiteSpace(report.Message)
            ? Failed(WithErrorTail("Worker finished without changing any file.", result))
            : Failed(WithErrorTail($"Worker finished without changing any file: {Summarize(report.Message)}", result));
    }

    private static IReadOnlyList<string>? Union(IReadOnlyList<string>? earlier, IReadOnlyList<string>? later) =>
        earlier is null ? later : later is null ? earlier : [.. earlier.Union(later, StringComparer.Ordinal)];

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>The later run's result with the tokens, cost and time of the runs a correction restarted added in.</summary>
    private static WorkerResult Accumulate(WorkerResult? earlier, WorkerResult later) => earlier is null
        ? later
        : later with
        {
            Tokens = earlier.Tokens is null ? later.Tokens : later.Tokens is null ? earlier.Tokens : earlier.Tokens.Add(later.Tokens),
            EstimatedCostUsd = earlier.EstimatedCostUsd is null ? later.EstimatedCostUsd : earlier.EstimatedCostUsd + (later.EstimatedCostUsd ?? 0),
            Duration = earlier.Duration + later.Duration,
        };

    /// <summary>The first line of the worker's message, capped, to keep the failure reason short.</summary>
    private static string Summarize(string message)
    {
        var line = message.Trim().Split('\n', 2)[0].Trim();
        return line.Length <= 200 ? line : line[..200] + "...";
    }

    private static string WithErrorTail(string reason, WorkerResult result) =>
        result.ErrorTail is null ? reason : $"{reason} Worker stderr: {result.ErrorTail}";

    /// <summary>
    /// What the user asked: the job's request for a subtask (its own prompt also carries the plan, which may name files),
    /// else the task's prompt.
    /// </summary>
    private async Task<string> RequestPromptAsync(TaskState state) =>
        (await JobOfAsync(state).ConfigureAwait(false))?.Prompt ?? state.Prompt;

    /// <summary>The request of the job the task belongs to; null without one or when it cannot be read.</summary>
    private async Task<JobCreated?> JobOfAsync(TaskState state)
    {
        if (state.JobId is null)
            return null;
        try
        {
            var events = await store.ReadJobAsync(state.JobId, 0, CancellationToken.None).ConfigureAwait(false);
            return events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the request of job {JobId}; task {TaskId} goes by its own prompt", state.JobId, state.Id);
            return null;
        }
    }

    /// <summary>
    /// The files the plan gave to the subtask of each branch to merge; null when the job cannot be read. A branch with
    /// no known subtask, or whose subtask declares no files, gives null.
    /// </summary>
    private async Task<Func<string, IReadOnlyList<string>?>?> FilesOfBranchesAsync(TaskState state)
    {
        if (state.JobId is null)
            return null;
        try
        {
            var subtaskOf = new Dictionary<string, string>();
            var files = new Dictionary<string, IReadOnlyList<string>?>();
            foreach (var e in await store.ReadJobAsync(state.JobId, 0, CancellationToken.None).ConfigureAwait(false))
            {
                if (e.Type == JobEventTypes.SubtaskScheduled && e.GetPayload<SubtaskScheduled>() is var scheduled)
                    subtaskOf[scheduled.Branch] = scheduled.SubtaskId;
                foreach (var subtask in PlannedIn(e))
                    files[subtask.Id] = subtask.Files;
            }
            return branch => subtaskOf.TryGetValue(branch, out var id) ? files.GetValueOrDefault(id) : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read who writes what in job {JobId}; the conflicts of task {TaskId} are not settled", state.JobId, state.Id);
            return null;
        }
    }

    /// <summary>The subtasks an event of the job brings, new or replaced.</summary>
    private static IEnumerable<Subtask> PlannedIn(TaskEvent e)
    {
        if (e.Type == JobEventTypes.PlanCreated)
            return e.GetPayload<PlanCreated>().Plan.Subtasks;
        if (e.Type == JobEventTypes.PlanAmended)
        {
            var amendment = e.GetPayload<PlanAmendment>();
            return [.. amendment.Added, .. amendment.Replaced];
        }
        return e.Type == JobEventTypes.PlanEarlyDispatched ? [e.GetPayload<EarlySubtaskDispatched>().Subtask] : [];
    }

    /// <summary>The files the caller and the plan declared for the task; null when the job cannot be read.</summary>
    private async Task<IReadOnlyList<string>?> DeclaredFilesAsync(TaskState state)
    {
        if (state.JobId is null)
            return [];
        try
        {
            var files = new List<string>();
            foreach (var e in await store.ReadJobAsync(state.JobId, 0, CancellationToken.None).ConfigureAwait(false))
            {
                if (e.Type == JobEventTypes.JobCreated)
                    files.AddRange(e.GetPayload<JobCreated>().Caller?.Files ?? []);
                files.AddRange(PlannedIn(e).Where(s => s.Id == state.SubtaskId).SelectMany(s => s.Files ?? []));
            }
            return files;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the declared files of job {JobId}; task {TaskId} gets copies of its dependencies", state.JobId, state.Id);
            return null;
        }
    }

    /// <summary>
    /// The shared worktree for a read-only task with nothing to merge; null when the task needs one of its own (also
    /// when the shared one is busy or cannot be prepared).
    /// </summary>
    private async Task<SharedWorktreeLease?> TryAcquireSharedWorktreeAsync(TaskState state, CancellationToken cancellationToken)
    {
        if (sharedWorktrees is null || state.MergeBranches.Count > 0 || !WorkerPrompts.IsReadOnly(state.Prompt))
            return null;
        try
        {
            return await sharedWorktrees.TryAcquireAsync(state.RepoPath, state.BaseCommit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not prepare the shared worktree of {Repo}; task {TaskId} uses its own", state.RepoPath, state.Id);
            return null;
        }
    }

    private static Terminal StepLimitFailure(string? message) =>
        Failed($"{WorkerFailures.MaxSteps}: {message ?? "step limit reached"}");

    /// <summary>A read-only task succeeds when the worker finished within its limits and answered.</summary>
    private static Terminal ReadOnlyOutcome(WorkerResult result)
    {
        // The final message is the model's unfinished text here, not a failure reason.
        if (result.StepLimitHit)
            return StepLimitFailure(null);
        var report = WorkerStatus.Parse(result.FinalMessage);
        var answered = !string.IsNullOrWhiteSpace(report.Message);
        if (result.ExitCode != 0)
        {
            return Failed(answered
                ? $"Worker exited with code {result.ExitCode}: {report.Message}"
                : WithErrorTail($"Worker exited with code {result.ExitCode} without an answer.", result));
        }
        return answered
            ? new Terminal(EventTypes.TaskCompleted, new TaskCompleted(true, false, Partial: report.Partial))
            : Failed("Worker finished without an answer.");
    }

    /// <summary>
    /// Verifies the commit in a clean worktree, recording the start and the result. TestsRan: the output showed at least
    /// one test (see <see cref="TestImpact.ShowsTestsRan"/>).
    /// </summary>
    private async Task<(VerificationResult Result, bool TestsRan)> VerifyAsync(
        TaskState state, string command, string commit, TimeSpan timeout, TestOverlay? overlay, CancellationToken cancellationToken)
    {
        var taskId = state.Id;
        await AppendAsync(taskId, EventTypes.VerifyStarted, new VerifyStarted(command, commit)).ConfigureAwait(false);
        var testsRan = false;
        var verification = await verifier.VerifyAsync(
            state.RepoPath,
            commit,
            paths.VerifyWorktree(taskId),
            command,
            timeout,
            line =>
            {
                if (TestImpact.ShowsTestsRan(line.Text))
                    Volatile.Write(ref testsRan, true);
                PublishOutput(state, EventTypes.VerifyOutput, line);
                return ValueTask.CompletedTask;
            },
            cancellationToken,
            overlay).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        await AppendAsync(taskId, EventTypes.VerifyFinished, new VerifyFinished(
            verification.Passed,
            verification.ExitCode,
            verification.TimedOut,
            (long)verification.Duration.TotalMilliseconds,
            verification.OutputTail)).ConfigureAwait(false);
        return (verification, Volatile.Read(ref testsRan));
    }

    private Task AppendAsync<T>(string taskId, string type, T payload)
    {
        CapatazTelemetry.Record(type, payload);
        return store.AppendAsync(taskId, type, payload, CancellationToken.None);
    }

    private Task FailAsync(string taskId, string reason) =>
        AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(reason, FailureCategoryClassifier.Classify(reason)));

    private void PublishOutput(TaskState state, string type, OutputLine line) =>
        hub.Publish(StreamEvent.Transient(state.Id, type, time.GetUtcNow(), new
        {
            stream = line.Stream == OutputStream.StdOut ? "stdout" : "stderr",
            line = line.Text,
        }, state.JobId, state.SubtaskId));

    // Serialized here with the plain web options: the payload keeps its null fields.
    private void PublishActivity(TaskState state, WorkerActivity activity) =>
        hub.Publish(StreamEvent.Transient(state.Id, EventTypes.WorkerActivity, time.GetUtcNow(),
            JsonSerializer.SerializeToElement(activity, JsonSerializerOptions.Web), state.JobId, state.SubtaskId));

    /// <summary>
    /// The subject is the task's title (a subtask's title) when it has one, else the prompt's first line. The prompt
    /// itself stays out: it carries the earlier conversation of the thread, and commits get pushed.
    /// </summary>
    internal static string CommitMessage(string taskId, string? title, string prompt, string? subtaskId = null)
    {
        var subject = (string.IsNullOrWhiteSpace(title) ? prompt : title).Split('\n', 2)[0].Trim();
        if (subject.Length > 60)
            subject = subject[..60] + "…";
        // The trailers tie the commit to its task and subtask, so a resume can recognise work already done.
        return CommitTrailers.Append($"capataz: {subject}\n\nTask {taskId}\n", taskId, subtaskId);
    }
}

/// <summary>Raw worker output goes to files, never to the database.</summary>
internal sealed class WorkerLog(string stdoutPath, string stderrPath) : IAsyncDisposable
{
    private StreamWriter? _stdout;
    private StreamWriter? _stderr;

    public async ValueTask WriteAsync(OutputLine line)
    {
        var writer = line.Stream == OutputStream.StdOut
            ? _stdout ??= Open(stdoutPath)
            : _stderr ??= Open(stderrPath);
        await writer.WriteLineAsync(line.Text).ConfigureAwait(false);
    }

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

    public async ValueTask DisposeAsync()
    {
        if (_stdout is not null)
            await _stdout.DisposeAsync().ConfigureAwait(false);
        if (_stderr is not null)
            await _stderr.DisposeAsync().ConfigureAwait(false);
    }
}
