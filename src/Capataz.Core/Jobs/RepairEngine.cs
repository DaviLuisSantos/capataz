using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Repairs a failed subtask or integration in two rungs: first with a cheap worker, then with the escalation worker
/// (Claude); <see cref="IModelPolicy"/> decides who runs each attempt and when a rung stops. Each attempt runs in a fresh
/// worktree on the branch being repaired; the backend commits, and the original verify command decides success.
/// A failed attempt that was committed stays on the branch, so the next attempt continues from there; except, with
/// <c>Repair.CleanCrossFamilyReset</c>, when the next attempt is of another model family: the branch goes back to where
/// it was before the failed attempt, whose diff is only shown in the prompt as a diagnostic.
/// </summary>
public sealed class RepairEngine(
    WorkerRegistry workers,
    IWorker escalation,
    WorktreeManager worktrees,
    Verifier verifier,
    IEventStore store,
    DataPaths paths,
    IOptions<CapatazOptions> options,
    TimeProvider? clock = null,
    IBudgetGuard? budget = null,
    DependencySync? dependencySync = null,
    IModelPolicy? policy = null,
    IWorkerHealth? health = null) : IRepairEngine
{
    private const string NeedsHuman = "needs_human";
    private const string CancelledReason = "cancelled";
    private const int MaxDiagnosticDiffChars = 12_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IModelPolicy _policy = policy ?? new ModelPolicy(store, options, budget);

    public async Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
    {
        var o = options.Value;
        var run = new RunState(request.FailureOutputTail);
        var target = request.SubtaskId is null ? "integration" : $"subtask:{request.SubtaskId}";
        var trigger = request.Kind switch
        {
            RepairKind.IntegrationConflict => "merge_conflict",
            RepairKind.IntegrationTest => "test_failed",
            RepairKind.SubtaskNoChanges => "no_changes",
            RepairKind.SubtaskMaxSteps => WorkerFailures.MaxSteps,
            RepairKind.CriticFeedback => "critic_feedback",
            _ => request.FailureOutputTail.Count == 0 ? "no_changes" : "build_failed",
        };

        var (allowed, force) = await JobBudgetContextAsync(request).ConfigureAwait(false);

        async Task<PolicyChoice> ChooseAsync(int rung, int attempt, string planned, IReadOnlyList<string>? excluded = null)
        {
            var choice = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Repair, request.JobId, request.SubtaskId, attempt, rung, planned, null, null,
                    allowed, force, RouteReasons.Repair, excluded, request.Kind),
                ct).ConfigureAwait(false);
            if (!choice.Proceed && choice.StopReason is not null)
                log?.LogInformation("Repair of {Target} in job {JobId}: rung {Rung} stopped: {Reason}",
                    target, request.JobId, rung, choice.StopReason);
            return choice;
        }

        // Rung 1: the cheap worker, plus an optional cross-model cheap attempt when configured.
        var rung1Name = request.RepairedWorkerName;
        var attemptedRung1 = new List<string>();
        var deniedRung1 = new List<string>();
        for (var attempt = 1; ; attempt++)
        {
            var excluded = attempt > o.Repair.Rung1Attempts ? attemptedRung1 : deniedRung1;
            var choice = await ChooseAsync(1, attempt, rung1Name, excluded.Count > 0 ? excluded : null).ConfigureAwait(false);
            if (!choice.Proceed)
                break;

            rung1Name = choice.Route.Worker;
            run.RungUsed = 1;
            var outcome = await RunAttemptAsync(request, target, trigger, 1, attempt, choice.Route, workers.Find(rung1Name), run, o, log, ct).ConfigureAwait(false);
            if (outcome.Commit is not null)
                return Succeeded(run, outcome.Commit);
            if (!attemptedRung1.Contains(rung1Name, StringComparer.OrdinalIgnoreCase))
                attemptedRung1.Add(rung1Name);
            if (outcome.Reason?.StartsWith(WorkerFailures.Denied, StringComparison.OrdinalIgnoreCase) == true
                && !deniedRung1.Contains(rung1Name, StringComparer.OrdinalIgnoreCase))
                deniedRung1.Add(rung1Name);
        }

        // Rung 2: the escalation worker.
        var escalated = false;
        for (var attempt = 1; ; attempt++)
        {
            var choice = await ChooseAsync(2, attempt, escalation.Name).ConfigureAwait(false);
            if (!choice.Proceed)
                break;

            run.ClaudeCalls++;
            if (!escalated)
            {
                escalated = true;
                if (o.Repair.Rung1Attempts > 0)
                    await AppendAsync(request, JobEventTypes.EscalationStarted, new EscalationStarted(target, 1, 2, escalation.Name)).ConfigureAwait(false);
            }

            run.RungUsed = 2;
            var outcome = await RunAttemptAsync(request, target, trigger, 2, attempt, choice.Route, escalation, run, o, log, ct).ConfigureAwait(false);
            if (outcome.Commit is not null)
                return Succeeded(run, outcome.Commit);
        }

        return new RepairOutcome(false, null, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, NeedsHuman);
    }

    /// <summary>
    /// Workers a swap may choose from and whether the job forces Claude calls: read from the job's own created event;
    /// without one (a repair outside a job stream), every registered worker is a candidate.
    /// </summary>
    private async Task<(IReadOnlyList<string> Allowed, bool Force)> JobBudgetContextAsync(RepairRequest request)
    {
        var events = await store.ReadAsync(request.JobId, 0, CancellationToken.None).ConfigureAwait(false);
        if (events.Count > 0 && events[0].Type == JobEventTypes.JobCreated)
        {
            var created = events[0].GetPayload<JobCreated>();
            return (created.AllowedWorkers, created.ForceClaude);
        }
        return ([.. workers.Names], false);
    }

    private static RepairOutcome Succeeded(RunState run, string commit) =>
        new(true, commit, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, null);

    /// <summary>Runs one attempt, emits its events and folds its cost into the run. Returns the verified commit (or null) and failure reason.</summary>
    private async Task<(string? Commit, string? Reason)> RunAttemptAsync(
        RepairRequest request, string target, string trigger, int rung, int attempt,
        RouteResolution route, IWorker? worker, RunState run, CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        var workerName = route.Worker;
        await AppendAsync(request, JobEventTypes.RepairStarted, new RepairStarted(target, rung, attempt, workerName, trigger, route)).ConfigureAwait(false);
        var started = _clock.GetTimestamp();

        var result = await ExecuteAsync(request, route, worker, run, o, log, ct).ConfigureAwait(false);

        var elapsedMs = (long)_clock.GetElapsedTime(started).TotalMilliseconds;
        if (result.Tokens is not null)
            run.Tokens = run.Tokens is null ? result.Tokens : run.Tokens.Add(result.Tokens);
        if (rung == 1)
            run.CostUsd += result.CostUsd ?? 0m;
        else
            run.EscalationCostUsd += result.CostUsd ?? 0m;
        if (result.Output.Count > 0)
            run.LastOutput = result.Output;

        await AppendAsync(request, JobEventTypes.RepairFinished,
            new RepairFinished(target, rung, attempt, result.Commit is not null, workerName, result.Tokens, result.CostUsd, elapsedMs, result.Reason)).ConfigureAwait(false);
        log?.LogInformation("Repair of {Target} rung {Rung} attempt {Attempt} with {Worker}: {Outcome}",
            target, rung, attempt, workerName, result.Commit is not null ? "succeeded" : result.Reason);
        // Only now that the partial usage is in the log may the cancellation go up.
        if (result.Cancelled)
            throw new OperationCanceledException(ct);
        return (result.Commit, result.Reason);
    }

    private async Task<AttemptResult> ExecuteAsync(
        RepairRequest request, RouteResolution route, IWorker? worker, RunState run,
        CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        var workerName = route.Worker;
        if (worker is null)
            return AttemptResult.Fail($"worker '{workerName}' is not available");

        var id = Guid.CreateVersion7().ToString("N");
        var worktree = paths.TaskWorktree("repair-" + id);
        var verifyPath = paths.VerifyWorktree("repair-" + id);
        TokenUsage? tokens = null;
        decimal? cost = null;
        try
        {
            var before = await worktrees.ResolveCommitAsync(request.RepoPath, request.Branch, ct).ConfigureAwait(false);
            await worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, worktree, request.Branch, ct).ConfigureAwait(false);

            // Before any merge is started: the reset would drop it.
            var family = ModelFamilies.Of(WorkerDefaults.Resolve(workerName, o), route.Model);
            string? discarded = null;
            if (o.Repair.CleanCrossFamilyReset
                && run.Previous is { Base: { } start } previous
                && before is not null && before != start
                && !string.Equals(previous.Family, family, StringComparison.OrdinalIgnoreCase))
            {
                discarded = await worktrees.DiffAsync(worktree, start, before, ct).ConfigureAwait(false);
                await worktrees.ResetHardAsync(worktree, start, ct).ConfigureAwait(false);
                log?.LogInformation("Repair of {Branch} with {Worker}: reset from {From} to {To}.", request.Branch, workerName, before, start);
                before = start;
            }
            run.Previous = (family, before);

            IReadOnlyList<string> conflicts = [];
            if (request.Kind == RepairKind.IntegrationConflict && request.MergeBranch is not null)
                conflicts = await worktrees.StartMergeAsync(worktree, request.MergeBranch, ct).ConfigureAwait(false);

            var prompt = RepairPrompt.Build(request, conflicts, run.LastOutput);
            if (discarded is not null)
                prompt += DiscardedAttempt(discarded);
            var timeout = TimeSpan.FromSeconds(Math.Max(1, o.SubtaskTimeoutSeconds));
            WorkerResult work;
            try
            {
                work = await worker.RunAsync(worktree, prompt, timeout, _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // A worker that breaks is a failed attempt, so the ladder goes on.
                log?.LogWarning(e, "Repair worker {Worker} failed on {Branch}.", workerName, request.Branch);
                health?.RecordFailure(workerName, $"worker error: {e.Message}", route.Model);
                return new AttemptResult(null, tokens, cost, [], $"worker error: {e.Message}");
            }
            tokens = work.Tokens;
            cost = work.EstimatedCostUsd;
            ct.ThrowIfCancellationRequested();
            if (work.Cancelled)
                throw new OperationCanceledException(ct);
            if (work.TimedOut)
            {
                health?.RecordFailure(workerName, "worker timed out", route.Model);
                return new AttemptResult(null, tokens, cost, [], "worker timed out");
            }
            if (work.FailureReason is not null)
            {
                health?.RecordFailure(workerName, work.FailureReason, route.Model);
                return new AttemptResult(null, tokens, cost, [], $"{WorkerFailures.Denied}: {work.FailureReason}");
            }
            if (work.ExitCode == 0)
                health?.RecordSuccess(workerName, route.Model);
            // A repair stopped by the step limit still gets its partial work committed and verified: it may be enough,
            // and if not, the next attempt continues from it (or, after a cross-family reset, only reads its diff).

            string commit;
            if (conflicts.Count > 0)
            {
                var left = await FilesWithMarkersAsync(worktree, conflicts, ct).ConfigureAwait(false);
                if (left.Count > 0)
                    return new AttemptResult(null, tokens, cost, [$"conflict markers remain in: {string.Join(", ", left)}"], "conflict markers remain");
                commit = await worktrees.CommitMergeAsync(worktree, $"capataz: resolve merge of {request.MergeBranch}", ct).ConfigureAwait(false);
            }
            else
            {
                var committed = await worktrees.CommitAllAsync(worktree, $"capataz: repair {request.Branch}", ct).ConfigureAwait(false);
                if (committed is null)
                    return new AttemptResult(null, tokens, cost, [], work.StepLimitHit ? WorkerFailures.MaxSteps : "no changes");
                if (dependencySync is not null)
                {
                    var sync = await dependencySync.SyncAndCommitAsync(worktree, committed, null, ct).ConfigureAwait(false);
                    var failedSync = sync.Runs.FirstOrDefault(r => !r.Succeeded);
                    if (failedSync is not null)
                        log?.LogWarning("Lockfile sync `{Command}` in '{Dir}' failed (exit {Exit}).", failedSync.Command, failedSync.Directory, failedSync.ExitCode);
                    committed = sync.Commit;
                }
                commit = committed.Commit;
            }

            if (string.IsNullOrWhiteSpace(request.VerifyCommand))
                return new AttemptResult(commit, tokens, cost, [], null);

            var verification = await verifier.VerifyAsync(
                request.RepoPath, commit, verifyPath, request.VerifyCommand,
                TimeSpan.FromSeconds(Math.Max(1, o.Repair.JobVerifyTimeoutSeconds)),
                _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
            if (verification.Cancelled)
                throw new OperationCanceledException(ct);
            var output = verification.OutputTail.TakeLast(Math.Max(1, o.Repair.OutputTailLines)).ToArray();
            return verification.Passed
                ? new AttemptResult(commit, tokens, cost, output, null)
                : new AttemptResult(null, tokens, cost, output, verification.TimedOut ? "verification timed out" : $"verification failed (exit {verification.ExitCode})");
        }
        // Once the job is cancelled, whatever breaks (a killed git or worker process included) is the cancellation.
        catch (Exception e) when (e is OperationCanceledException || ct.IsCancellationRequested)
        {
            return new AttemptResult(null, tokens, cost, [], CancelledReason, Cancelled: true);
        }
        catch (GitException e)
        {
            log?.LogWarning(e, "Repair attempt for {Branch} failed in git.", request.Branch);
            return new AttemptResult(null, tokens, cost, [], $"git error: {e.Message}");
        }
        finally
        {
            try
            {
                await worktrees.RemoveWorktreeAsync(request.RepoPath, worktree, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Could not remove repair worktree {Path}.", worktree);
            }
        }
    }

    /// <summary>The prompt section about a failed attempt that was taken off the branch.</summary>
    private static string DiscardedAttempt(string diff)
    {
        var shown = diff.Length <= MaxDiagnosticDiffChars ? diff : diff[..MaxDiagnosticDiffChars] + "\n[diff truncated]";
        return $"""


            ## Previous attempt (discarded, diagnostic only)
            Another model tried this and failed verification. Its changes were removed and are NOT in this working copy,
            whatever is said above. Use the diff only to understand what did not work; do not apply it as it is.
            ~~~~diff
            {shown.TrimEnd()}
            ~~~~

            """;
    }

    private static async Task<List<string>> FilesWithMarkersAsync(string worktree, IReadOnlyList<string> files, CancellationToken ct)
    {
        var left = new List<string>();
        foreach (var f in files)
        {
            var path = Path.Combine(worktree, f);
            if (!File.Exists(path))
                continue;
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            if (text.Split('\n').Any(l => l.StartsWith("<<<<<<< ", StringComparison.Ordinal) || l.StartsWith(">>>>>>> ", StringComparison.Ordinal)))
                left.Add(f);
        }
        return left;
    }

    private Task AppendAsync<T>(RepairRequest request, string type, T payload) =>
        store.AppendAsync(request.JobId, type, payload, new EventScope(request.JobId, request.SubtaskId), CancellationToken.None);

    private sealed record AttemptResult(
        string? Commit, TokenUsage? Tokens, decimal? CostUsd, IReadOnlyList<string> Output, string? Reason, bool Cancelled = false)
    {
        public static AttemptResult Fail(string reason) => new(null, null, null, [], reason);
    }

    private sealed class RunState(IReadOnlyList<string> initialOutput)
    {
        public int RungUsed;
        public int ClaudeCalls;
        public TokenUsage? Tokens;
        public decimal CostUsd;
        public decimal EscalationCostUsd;
        public IReadOnlyList<string> LastOutput = initialOutput;
        /// <summary>Model family of the last attempt and the branch's commit when it started.</summary>
        public (string Family, string? Base)? Previous;
    }
}
