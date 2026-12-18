using System.Text;
using System.Text.Json;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Telemetry;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Orchestration;

/// <summary>
/// Runs one task end to end: worktree → worker (edits only) → commit → verify in a clean worktree → cleanup.
/// A read-only task stops after the worker: its answer is the result, and it runs in the repository's shared worktree
/// when that one is free. Every step is recorded as a durable event.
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
    ToolCallRecorder recorder)
{
    /// <summary>Shortest time limit a run restarted by a correction gets, even when the task's limit is almost used up.</summary>
    private static readonly TimeSpan MinRestartLimit = TimeSpan.FromSeconds(30);

    public async Task RunAsync(string taskId, CancellationToken cancellationToken, CancellationToken shutdownToken)
    {
        var state = TaskProjection.Fold(await store.ReadAsync(taskId, 0, CancellationToken.None).ConfigureAwait(false));
        if (state is null || state.IsTerminal)
            return;

        using var span = CapatazTelemetry.StartTask(state);
        var worktreePath = paths.TaskWorktree(taskId);
        Terminal terminal;
        try
        {
            terminal = await ExecuteAsync(state, worktreePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            terminal = shutdownToken.IsCancellationRequested
                ? Failed("interrupted (server shutting down)")
                : new Terminal(EventTypes.TaskCancelled, new TaskCancelled("Cancelled by request."));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {TaskId} failed", taskId);
            terminal = Failed($"Unexpected error: {ex.Message}");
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

    private async Task<Terminal> ExecuteAsync(TaskState state, string worktreePath, CancellationToken cancellationToken)
    {
        var taskId = state.Id;
        var branch = state.Branch;
        var timeout = TimeSpan.FromSeconds(state.TimeoutSeconds);

        cancellationToken.ThrowIfCancellationRequested();
        var worker = workers.Find(state.Worker);
        if (worker is null)
            return Failed($"Unknown worker '{state.Worker}'.");

        // Released on return, so a finished task has already freed the shared worktree. It gets no branch and stays.
        await using var shared = await TryAcquireSharedWorktreeAsync(state, cancellationToken).ConfigureAwait(false);
        if (shared is not null)
            worktreePath = shared.Path;
        else
            await worktrees.CreateBranchWorktreeAsync(state.RepoPath, worktreePath, branch, state.BaseCommit, cancellationToken).ConfigureAwait(false);

        string? headCommit = null;
        IReadOnlyList<string>? mergedBranches = null;
        if (state.MergeBranches.Count > 0)
        {
            var merge = await worktrees.MergeAsync(worktreePath, state.MergeBranches, cancellationToken).ConfigureAwait(false);
            if (!merge.Succeeded)
                return Failed($"merge conflict with {merge.ConflictBranch}: {string.Join(", ", merge.ConflictFiles)}");
            headCommit = merge.HeadCommit;
            mergedBranches = state.MergeBranches;
        }
        await AppendAsync(taskId, EventTypes.WorktreeCreated,
            new WorktreeCreated(worktreePath, branch, state.BaseCommit, headCommit, mergedBranches)).ConfigureAwait(false);

        RepoConfig? repoConfig = null;
        if (shared is null && !WorkerPrompts.IsReadOnly(state.Prompt))
        {
            try { repoConfig = RepoConfig.Load(state.RepoPath); } catch (InvalidDataException ex) { return Failed(ex.Message); }
            if (WorktreeSetup.HasWork(repoConfig, forVerify: false))
            {
                var setup = await WorktreeSetup.RunAsync(
                    state.RepoPath, worktreePath, repoConfig!.CopyFiles, repoConfig.SetupCommand,
                    repoConfig.SetupTimeoutSeconds, time, cancellationToken, repoConfig.CopyDirectories).ConfigureAwait(false);
                await AppendAsync(taskId, EventTypes.WorktreeSetup,
                    new WorktreeSetupFinished(setup.CopiedFiles, setup.Command, setup.Succeeded, setup.DurationMs, setup.Error, setup.Directories)).ConfigureAwait(false);
                if (!setup.Succeeded)
                    return Failed($"worktree setup failed: {setup.Error}");
            }
        }

        await AppendAsync(taskId, EventTypes.WorkerStarted, new WorkerStarted(worker.Name, WorkerValues.Clean(state.Model) ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultModel),
            WorkerValues.Clean(state.Effort) ?? WorkerValues.Clean((worker as IWorkerDefaults)?.DefaultEffort))).ConfigureAwait(false);
        WorkerResult result;
        var activities = new WorkerActivityParser();
        var stuckOptions = options?.Value.StuckDetection ?? new StuckDetectionOptions();
        var detector = stuckOptions.Enabled ? new StuckDetector(stuckOptions, time) : null;
        var trajectory = new TrajectoryTracker(options?.Value.Trajectory, WorkerPrompts.IsReadOnly(state.Prompt), time);
        using var stuckCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idleTimer = detector is not null && stuckOptions.MaxIdleSeconds > 0
            ? new Timer(_ =>
            {
                if (detector.CheckIdle() is not null)
                    try { stuckCts.Cancel(); } catch (ObjectDisposedException) { }
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))
            : null;
        // A correction (/corrigir) goes to the worker's running session when the worker accepts it; otherwise the run is
        // cancelled and starts again in the same worktree, keeping its changes, with the corrections added to the prompt.
        var steering = steeringRegistry?.Open(taskId);
        var settings = SettingsFor(worker, state);
        if (steering is not null)
            settings = (settings ?? new WorkerSettings()) with { Steering = steering };
        var runClock = System.Diagnostics.Stopwatch.StartNew();
        WorkerResult? earlier = null;
        try
        {
            await using var log = new WorkerLog(paths.WorkerLog(taskId), paths.WorkerStderrLog(taskId));
            var limit = timeout;
            while (true)
            {
                using var runCts = CancellationTokenSource.CreateLinkedTokenSource(stuckCts.Token);
                var prompt = steering is null ? state.Prompt : WorkerSteering.WithCorrections(state.Prompt, steering.BeginRun(runCts));
                // One recorded run per execution of the worker, restarts included; Dispose closes what stayed running.
                using var calls = recorder?.Begin(state.JobId, taskId, state.SubtaskId, ToolCallSource.Worker, worker.Name);
                try
                {
                    result = await worker.RunAsync(
                        worktreePath,
                        prompt,
                        limit,
                        async line =>
                        {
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
                            if (tripped is not null)
                                try { stuckCts.Cancel(); } catch (ObjectDisposedException) { }
                        },
                        runCts.Token,
                        settings).ConfigureAwait(false);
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
            if (steering is not null)
                steeringRegistry!.Close(taskId, steering);
        }
        if (earlier is not null)
            result = Accumulate(earlier, result);

        var stuckReason = !cancellationToken.IsCancellationRequested ? detector?.TriggeredReason ?? trajectory.TriggeredReason : null;
        var trajectorySummary = trajectory.Summary();
        if (stuckReason is not null)
            health?.RecordFailure(worker.Name, WorkerFailures.Stuck, state.Model);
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
            trajectorySummary)).ConfigureAwait(false);
        if (stuckReason is not null && detector?.TriggeredReason is null && trajectorySummary.Escalated)
            await AppendAsync(taskId, EventTypes.TrajectoryEscalated, new TrajectoryEscalated(stuckReason, trajectorySummary)).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (stuckReason is not null)
            return Failed($"{WorkerFailures.Stuck}: {stuckReason}");
        if (result.TimedOut)
        {
            if (!WorkerPrompts.IsReadOnly(state.Prompt))
            {
                var partialCommit = await worktrees.CommitAllAsync(
                    worktreePath, CommitMessage(taskId, state.Title, state.Prompt, state.SubtaskId), cancellationToken).ConfigureAwait(false);
                if (partialCommit is not null)
                {
                    await AppendAsync(taskId, EventTypes.ChangesCommitted,
                        new ChangesCommitted(partialCommit.Commit, partialCommit.Files)).ConfigureAwait(false);
                    return Failed(
                        $"{WorkerFailures.MaxSteps}: worker timed out after {state.TimeoutSeconds}s with partial changes ({partialCommit.Files.Count} file(s)); continuing from partial work.");
                }
            }
            return Failed($"Worker timed out after {state.TimeoutSeconds}s; process tree killed.");
        }
        // The CLI ended its session on a denied permission: whatever it changed is not a result, and silence is not success.
        if (result.FailureReason is not null)
        {
            var failureReason = WorkerFailures.IsPermissionDenial(result.FailureReason)
                ? $"{WorkerFailures.Denied}: {result.FailureReason}"
                : result.FailureReason;
            return Failed(failureReason);
        }
        // Nothing to commit, sync or verify: whatever the worktree holds is discarded with it.
        if (WorkerPrompts.IsReadOnly(state.Prompt))
            return ReadOnlyOutcome(result);

        var commit = await worktrees.CommitAllAsync(worktreePath, CommitMessage(taskId, state.Title, state.Prompt, state.SubtaskId), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string>? syncedFiles = null;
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
            syncedFiles = sync.SyncedFiles;
        }
        var report = WorkerStatus.Parse(result.FinalMessage);
        if (commit is null)
        {
            if (result.StepLimitHit)
                return StepLimitFailure(report.Message);
            if (result.ExitCode != 0)
                return Failed(WithErrorTail($"Worker exited with code {result.ExitCode} without changing any file.", result));
            // The worker said why it changed nothing (a question, work already done, missing context): its message is
            // the answer, with nothing to repair or escalate.
            if (report.NoChange is { } why && !string.IsNullOrWhiteSpace(report.Message))
                return new Terminal(EventTypes.TaskCompleted,
                    new TaskCompleted(true, false, $"{WorkerFailures.NoChangesWarning}: {Summarize(why)}", NoChanges: true));
            // A change task that touched nothing without saying why failed, even with a message: it goes to the
            // no_changes repair.
            return string.IsNullOrWhiteSpace(report.Message)
                ? Failed(WithErrorTail("Worker finished without changing any file.", result))
                : Failed(WithErrorTail($"Worker finished without changing any file: {Summarize(report.Message)}", result));
        }
        await AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(commit.Commit, commit.Files)).ConfigureAwait(false);

        // At the step limit the partial work is delivered with a warning, unless verification rejects it.
        var warning = result.StepLimitHit ? WorkerFailures.StepLimitWarning : null;

        // No command: nothing to verify; the task is approved without verification.
        if (string.IsNullOrWhiteSpace(state.TestCommand))
            return new Terminal(EventTypes.TaskCompleted, new TaskCompleted(true, false, warning, Partial: report.Partial));

        // Test guard: a worker must not pass by editing, deleting or skipping the tests that already existed, nor by
        // touching CI configuration or a lockfile on its own (the lockfiles the dependency sync wrote are exempt).
        // What the worker started from is the merged head when dependencies were merged, else the base commit.
        TestOverlay? overlay = null;
        IReadOnlyList<string> modifiedTests = [];
        var testGuard = options?.Value.TestGuard ?? true;
        var protectOptions = options?.Value.ProtectedFiles ?? new ProtectedFilesOptions();
        var protect = protectOptions.Ci || protectOptions.Lockfiles
            ? ProtectedFiles.For(protectOptions, await RequestPromptAsync(state).ConfigureAwait(false), syncedFiles)
            : null;
        if (testGuard || protect is not null)
        {
            var guardBase = headCommit ?? state.BaseCommit;
            var guard = await TestGuard.InspectAsync(
                worktrees, state.RepoPath, guardBase, commit.Commit,
                testGuard ? Jobs.TestFilePatterns.Matcher(repoConfig?.TestFilePatterns) : _ => false, cancellationToken,
                protect).ConfigureAwait(false);
            overlay = guard.Overlay(guardBase);
            modifiedTests = [.. guard.ModifiedTests, .. guard.DeletedTests];
            if (overlay is not null || guard.Tampered)
            {
                await AppendAsync(taskId, EventTypes.TestsGuarded, new TestsGuarded(
                    overlay?.RestorePaths ?? Array.Empty<string>(),
                    guard.Findings.Select(f => $"{f.File}: {f.Kind}: {f.Line}").ToList())).ConfigureAwait(false);
            }
            // No tests run: the failure goes straight to the repair.
            if (guard.Tampered)
                return Failed(TestGuard.Describe(guard));
        }

        // Documentation does not change what a plain dotnet build or test does. The diff is from the base, not from the
        // last commit, so merged dependencies and commits the worker made itself count too.
        if (overlay is null && Jobs.JobVerifier.IsPlainDotnetCommand(state.TestCommand)
            && Jobs.JobVerifier.IsDocsOnlyChange(await worktrees.ChangedFilesAsync(
                state.RepoPath, state.BaseCommit, commit.Commit, cancellationToken).ConfigureAwait(false)))
        {
            await AppendAsync(taskId, EventTypes.VerifyStarted, new VerifyStarted(state.TestCommand, commit.Commit)).ConfigureAwait(false);
            await AppendAsync(taskId, EventTypes.VerifyFinished, new VerifyFinished(
                true, 0, false, 0, [$"Skipped '{state.TestCommand}': docs-only change."])).ConfigureAwait(false);
            return new Terminal(EventTypes.TaskCompleted, new TaskCompleted(true, true, warning, Partial: report.Partial));
        }

        // Fast gate: only this subtask's tests run here; integration and repairs run the complete command.
        // Existing tests the worker touched are restored from the base, so they do not narrow the gate.
        IReadOnlyList<string> gateFiles = modifiedTests.Count == 0
            ? commit.Files
            : commit.Files.Where(f => !modifiedTests.Contains(f, StringComparer.Ordinal)).ToList();
        var narrowed = options?.Value.FastGate == true ? TestImpact.Narrow(state.TestCommand, gateFiles) : null;
        var (passed, testsRan) = await VerifyAsync(
            state, narrowed ?? state.TestCommand, commit.Commit, timeout, overlay, cancellationToken).ConfigureAwait(false);
        // The filter matched no test, so the pass says nothing: the complete command decides.
        if (narrowed is not null && passed && !testsRan)
            (passed, _) = await VerifyAsync(state, state.TestCommand, commit.Commit, timeout, overlay, cancellationToken).ConfigureAwait(false);
        // A rejected partial work stays on the branch, so a repair can continue from it.
        if (!passed && result.StepLimitHit)
            return StepLimitFailure(report.Message);
        return new Terminal(EventTypes.TaskCompleted,
            new TaskCompleted(passed, true, warning, Partial: passed ? report.Partial : null));
    }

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
    private async Task<string> RequestPromptAsync(TaskState state)
    {
        if (state.JobId is null)
            return state.Prompt;
        try
        {
            var events = await store.ReadJobAsync(state.JobId, 0, CancellationToken.None).ConfigureAwait(false);
            return events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>().Prompt ?? state.Prompt;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the request of job {JobId}; task {TaskId} is guarded with its own prompt", state.JobId, state.Id);
            return state.Prompt;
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
    private async Task<(bool Passed, bool TestsRan)> VerifyAsync(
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
        return (verification.Passed, Volatile.Read(ref testsRan));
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
