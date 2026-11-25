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
/// Repairs a failed subtask or integration in two rungs: first with the cheap worker (<c>Repair.Rung1Worker</c> or the
/// worker that failed), then, within a per-job budget, with the escalation worker (Claude). Each attempt runs in a fresh
/// worktree on the branch being repaired; the backend commits, and the original verify command decides success.
/// A failed attempt that was committed stays on the branch, so the next attempt continues from there.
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
    DependencySync? dependencySync = null) : IRepairEngine
{
    private const string NeedsHuman = "needs_human";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _claudeCalls = new(StringComparer.Ordinal);

    public async Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
    {
        var o = options.Value;
        var repair = o.Repair;
        var run = new RunState(request.FailureOutputTail);
        var target = request.SubtaskId is null ? "integration" : $"subtask:{request.SubtaskId}";
        var trigger = request.Kind switch
        {
            RepairKind.IntegrationConflict => "merge_conflict",
            RepairKind.IntegrationTest => "test_failed",
            RepairKind.SubtaskNoChanges => "no_changes",
            RepairKind.SubtaskMaxSteps => WorkerFailures.MaxSteps,
            _ => request.FailureOutputTail.Count == 0 ? "no_changes" : "build_failed",
        };

        // Rung 1: the cheap worker.
        var rung1Name = string.IsNullOrWhiteSpace(repair.Rung1Worker) ? request.RepairedWorkerName : repair.Rung1Worker!;
        var (allowed, force) = budget is null ? ([], false) : await JobBudgetContextAsync(request, rung1Name).ConfigureAwait(false);
        for (var attempt = 1; attempt <= repair.Rung1Attempts; attempt++)
        {
            if (budget is not null)
            {
                var decision = await budget.CheckWorkerAsync(rung1Name, allowed, request.JobId, request.SubtaskId, force, ct).ConfigureAwait(false);
                if (decision.Action == BudgetAction.Refuse)
                {
                    log?.LogInformation("Repair of {Target} in job {JobId}: rung 1 refused by the budget guard.", target, request.JobId);
                    break;
                }
                if (decision.Action == BudgetAction.Swap)
                    rung1Name = decision.Worker;
            }

            // Claude is never the cheap worker: it only repairs on rung 2, under the Claude call limits.
            if (string.Equals(rung1Name, "claude", StringComparison.OrdinalIgnoreCase))
                break;

            var rung1Worker = workers.Find(rung1Name);
            run.RungUsed = 1;
            var commit = await RunAttemptAsync(request, target, trigger, 1, attempt, rung1Name, rung1Worker, run, o, log, ct).ConfigureAwait(false);
            if (commit is not null)
                return Succeeded(run, commit);
        }

        // Rung 2: the escalation worker, limited per job.
        var escalated = false;
        for (var attempt = 1; attempt <= repair.Rung2Attempts; attempt++)
        {
            if (budget is not null
                && (await budget.CheckClaudeCallAsync(request.JobId, force, ct).ConfigureAwait(false)).Action == BudgetAction.Refuse)
            {
                log?.LogInformation("Repair of {Target} in job {JobId}: Claude call refused by the budget guard.", target, request.JobId);
                break;
            }

            if (!TryReserveClaudeCall(request.JobId, repair.MaxClaudeCalls))
            {
                log?.LogInformation("Repair of {Target} in job {JobId}: Claude call budget ({Max}) exhausted.", target, request.JobId, repair.MaxClaudeCalls);
                break;
            }

            run.ClaudeCalls++;
            if (!escalated)
            {
                escalated = true;
                if (repair.Rung1Attempts > 0)
                    await AppendAsync(request, JobEventTypes.EscalationStarted, new EscalationStarted(target, 1, 2, escalation.Name)).ConfigureAwait(false);
            }

            run.RungUsed = 2;
            var commit = await RunAttemptAsync(request, target, trigger, 2, attempt, escalation.Name, escalation, run, o, log, ct).ConfigureAwait(false);
            if (commit is not null)
                return Succeeded(run, commit);
        }

        return new RepairOutcome(false, null, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, NeedsHuman);
    }

    /// <summary>
    /// Workers a swap may choose from and whether the job forces Claude calls: read from the job's own created event;
    /// without one (a repair outside a job stream), every registered worker is a candidate.
    /// </summary>
    private async Task<(IReadOnlyList<string> Allowed, bool Force)> JobBudgetContextAsync(RepairRequest request, string worker)
    {
        var events = await store.ReadJobAsync(request.JobId, 0, CancellationToken.None).ConfigureAwait(false);
        if (events.Count > 0 && events[0].Type == JobEventTypes.JobCreated)
        {
            var created = events[0].GetPayload<JobCreated>();
            return (created.AllowedWorkers, created.ForceClaude);
        }
        return ([worker, .. workers.Names.Where(n => !string.Equals(n, worker, StringComparison.OrdinalIgnoreCase))], false);
    }

    private static RepairOutcome Succeeded(RunState run, string commit) =>
        new(true, commit, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, null);

    private bool TryReserveClaudeCall(string jobId, int max)
    {
        lock (_gate)
        {
            var used = _claudeCalls.GetValueOrDefault(jobId);
            if (used >= max)
                return false;
            _claudeCalls[jobId] = used + 1;
            return true;
        }
    }

    /// <summary>Runs one attempt, emits its events and folds its cost into the run. Returns the verified commit, or null.</summary>
    private async Task<string?> RunAttemptAsync(
        RepairRequest request, string target, string trigger, int rung, int attempt,
        string workerName, IWorker? worker, RunState run, CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        await AppendAsync(request, JobEventTypes.RepairStarted, new RepairStarted(target, rung, attempt, workerName, trigger)).ConfigureAwait(false);
        var started = _clock.GetTimestamp();

        var result = await ExecuteAsync(request, workerName, worker, run.LastOutput, o, log, ct).ConfigureAwait(false);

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
        return result.Commit;
    }

    private async Task<AttemptResult> ExecuteAsync(
        RepairRequest request, string workerName, IWorker? worker, IReadOnlyList<string> failureOutput,
        CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        if (worker is null)
            return AttemptResult.Fail($"worker '{workerName}' is not available");

        var id = Guid.CreateVersion7().ToString("N");
        var worktree = paths.TaskWorktree("repair-" + id);
        var verifyPath = paths.VerifyWorktree("repair-" + id);
        TokenUsage? tokens = null;
        decimal? cost = null;
        try
        {
            await worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, worktree, request.Branch, ct).ConfigureAwait(false);

            IReadOnlyList<string> conflicts = [];
            if (request.Kind == RepairKind.IntegrationConflict && request.MergeBranch is not null)
                conflicts = await worktrees.StartMergeAsync(worktree, request.MergeBranch, ct).ConfigureAwait(false);

            var prompt = RepairPrompt.Build(request, conflicts, failureOutput);
            var timeout = TimeSpan.FromSeconds(Math.Max(1, o.SubtaskTimeoutSeconds));
            var work = await worker.RunAsync(worktree, prompt, timeout, _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
            tokens = work.Tokens;
            cost = work.EstimatedCostUsd;
            ct.ThrowIfCancellationRequested();
            if (work.Cancelled)
                throw new OperationCanceledException(ct);
            if (work.TimedOut)
                return new AttemptResult(null, tokens, cost, [], "worker timed out");
            // A repair stopped by the step limit still gets its partial work committed and verified: it may be enough,
            // and if not, the next attempt continues from it.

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

    private sealed record AttemptResult(string? Commit, TokenUsage? Tokens, decimal? CostUsd, IReadOnlyList<string> Output, string? Reason)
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
    }
}
