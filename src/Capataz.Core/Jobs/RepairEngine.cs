using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Telemetry;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Repairs a failed subtask or integration in two rungs: first with a cheap worker, then with the escalation worker
/// (Claude); <see cref="IModelPolicy"/> decides who runs each attempt and when a rung stops. With
/// <c>Repair.RaceAfterRung2</c>, a subtask that the escalation could not repair either gets a race of two workers of
/// different model families (rung 3, see <see cref="RaceRung"/>). Each attempt runs in a fresh
/// worktree on the branch being repaired; the backend commits, and the original verify command decides success.
/// A failed attempt that was committed stays on the branch, so the next attempt continues from there; except, with
/// <c>Repair.CleanCrossFamilyReset</c>, when the next attempt is of another model family: the branch goes back to where
/// it was before the failed attempt, whose diff is only shown in the prompt as a diagnostic.
/// With <see cref="RepairRequest.FailedCheck"/> the branch only moves forward to an attempt the check finds no worse: any other goes
/// back to the best commit so far, and the next prompt says what it broke. One it finds strictly better is kept across families too.
/// An attempt sets the worktree up (<c>.capataz.json</c>) before the worker runs, streams the worker's output and activity
/// and the verification's output live on <paramref name="hub"/> (as a task of the job would), stops a worker that is stuck
/// or mute, and runs inside a <paramref name="slots"/> slot when one is given.
/// What a worker said in an attempt that changed nothing goes into the next prompt. It can end the repair: with success when
/// the subtask itself changed nothing and the worker says nothing needs to, and with failure when it needs a file it may not
/// edit, or when a second worker says nothing needs changing where the verification decides.
/// What failed attempts tried is kept (<see cref="DeadEndEntry"/>): the next ones are told not to repeat it, and a failed repair
/// hands it over in its outcome.
/// </summary>
public sealed class RepairEngine(
    WorkerRegistry workers,
    IWorker escalation,
    WorktreeManager worktrees,
    Verifier verifier,
    IEventStore store,
    DataPaths paths,
    IOptions<CapatazOptions> options,
    IModelPolicy policy,
    TimeProvider clock,
    IBudgetGuard budget,
    DependencySync dependencySync,
    IWorkerHealth health,
    ProcessSlots slots,
    TaskEventHub hub,
    IWorkerCatalog catalog,
    ToolCallRecorder recorder,
    MemoryRecall recall,
    JobMcp jobMcp,
    IWorkspaceStore workspaces,
    IKindRegistry kinds) : IRepairEngine
{
    /// <summary>The rung of the race run when a subtask's escalation failed too (<c>Repair.RaceAfterRung2</c>).</summary>
    public const int RaceRung = 3;

    private const string NeedsHuman = "needs_human";
    private const string CancelledReason = "cancelled";
    private const int MaxDiagnosticDiffChars = 12_000;
    private const int MaxSaidChars = 400;
    private const int MaxApproachChars = 200;
    private const int MaxApproachFiles = 6;
    /// <summary>A longer final message is the worker talking about its work, not a CLI saying the quota is over.</summary>
    private const int MaxQuotaNoticeChars = 300;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IModelPolicy _policy = policy;

    /// <summary>The job's request and the number of subtasks of its last plan (1 without one).</summary>
    private async Task<(JobCreated? Job, int Subtasks, string? Left)> JobAsync(string jobId, CancellationToken ct)
    {
        var events = await store.ReadAsync(jobId, 0, ct).ConfigureAwait(false);
        return (events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>(),
            EffectivePlan.From(events)?.Subtasks.Count ?? 1,
            Left(events));

        // What the workers said they left undone, as the last of them that said something sees it.
        static string? Left(IEnumerable<TaskEvent> events)
        {
            var left = new List<string>();
            foreach (var e in events)
            {
                if (e.Type == EventTypes.TaskCompleted && e.GetPayload<TaskCompleted>().Partial is { } partial)
                    left.Add(partial);
                else if (e.Type == JobEventTypes.RepairFinished
                    && e.GetPayload<RepairFinished>() is { Succeeded: true, Partial: { } now })
                    left = now.Length > 0 ? [now] : [];
            }
            return left.Count == 0 ? null : string.Join("; ", left);
        }
    }

    /// <summary>
    /// What the run of the subtask failed with, from the job's log: loops and step limits can both leave guarded work on the branch. Null for the other kinds or when the log does not say.
    /// </summary>
    private async Task<string?> FailureReasonAsync(RepairRequest request, CancellationToken ct)
    {
        if (request is not { Kind: RepairKind.SubtaskMaxSteps or RepairKind.SubtaskNoChanges, SubtaskId: { } subtask })
            return null;
        var events = await store.ReadJobAsync(request.JobId, 0, ct).ConfigureAwait(false);
        return events.LastOrDefault(e => e.Type == EventTypes.TaskFailed && e.SubtaskId == subtask)?.GetPayload<TaskFailed>().Reason;
    }

    /// <summary>
    /// Climbs the ladder; when its last attempt found the quota of the provider used up, and the provider said when it comes back, waits
    /// for it as a subtask does (<see cref="AdmissionOptions"/>) and climbs again: what is to be repaired did not get its attempt.
    /// With an accepted commit to deliver (<see cref="RepairRequest.HoldsAccepted"/>) it waits at most <see cref="HeldWait"/>.
    /// </summary>
    public async Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
    {
        using var role = FreeCallScope.EnterRole(FreeCallRoles.Repair);
        // A repair outside the run of a job (a merge, an update of the base) has no scope yet.
        using var privacy = Privacy.DataScope.Ensure(options.Value, request.RepoPath,
            sent => AppendAsync(request, JobEventTypes.DataSent, sent));
        var run = new RunState(request.FailureOutputTail);
        var target = TargetOf(request);
        var loop = (await FailureReasonAsync(request, ct).ConfigureAwait(false))
            ?.StartsWith(WorkerFailures.Stuck, StringComparison.Ordinal) == true;
        if (loop)
        {
            // A restart or a resume must not replenish the budget. Only verified completion or an explicit
            // request to start from scratch begins a new recovery epoch.
            var history = await store.ReadJobAsync(request.JobId, 0, ct).ConfigureAwait(false);
            foreach (var item in history.Reverse())
            {
                if (item.Type == JobEventTypes.SubtaskCompleted
                    && item.GetPayload<SubtaskCompleted>().SubtaskId == request.SubtaskId)
                    break;
                if (item.Type == JobEventTypes.SubtaskRetryRequested
                    && item.GetPayload<SubtaskRetryRequested>() is { FromScratch: true } retry && retry.SubtaskId == request.SubtaskId)
                    break;
                if (item.Type == JobEventTypes.RepairStarted
                    && item.GetPayload<RepairStarted>() is { Trigger: WorkerFailures.Stuck, Rung: > 0 } prior && prior.Target == target)
                    return new RepairOutcome(false, null, 0, 0, run.LastOutput, null, 0, 0, NeedsHuman, null,
                        LastReason: "stuck_loop: automatic recovery already attempted; review saved work before retrying");
            }
        }
        var since = _clock.GetUtcNow();
        var told = false;
        while (true)
        {
            var outcome = await ClimbAsync(request, run, loop, log, ct).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            if (outcome.Succeeded || run.Damage is not null || run.Halted || !FailureClassifier.ComesBack(run.LastReason)
                || FailureClassifier.ParseRetryAfter(run.LastReason, now) is not { } back)
                return outcome;

            var admission = options.Value.Admission;
            var delay = TimeSpan.FromSeconds(Math.Max(back.TotalSeconds, admission.PollSeconds));
            if (admission.MaxWaitHours > 0 && now + delay > since + TimeSpan.FromHours(admission.MaxWaitHours)
                || request.HoldsAccepted && now + delay > since + HeldWait)
                return outcome;
            if (!told)
            {
                told = true;
                await AppendAsync(request, JobEventTypes.RepairWaiting,
                    new RepairWaiting(TargetOf(request), run.LastReason ?? "", now + delay)).ConfigureAwait(false);
            }
            log?.LogInformation("Repair in job {JobId} waits {Delay} for the quota: {Reason}", request.JobId, delay, run.LastReason);
            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            run.Stops.Clear();
        }
    }

    /// <summary>How long a repair that is only an improvement keeps a delivery waiting for quota.</summary>
    private static readonly TimeSpan HeldWait = TimeSpan.FromMinutes(30);

    private static string TargetOf(RepairRequest request) =>
        request.SubtaskId is null ? "integration" : $"subtask:{request.SubtaskId}";

    private async Task<RepairOutcome> ClimbAsync(RepairRequest request, RunState run, bool loop, ILogger? log, CancellationToken ct)
    {
        var o = options.Value;
        var target = TargetOf(request);
        var trigger = request.Kind switch
        {
            RepairKind.IntegrationConflict => "merge_conflict",
            RepairKind.IntegrationTest => "test_failed",
            RepairKind.SubtaskNoChanges => "no_changes",
            RepairKind.SubtaskMaxSteps => loop ? WorkerFailures.Stuck : WorkerFailures.MaxSteps,
            RepairKind.CriticFeedback => "critic_feedback",
            RepairKind.CheckFindings => "check_findings",
            RepairKind.VisualFeedback => "visual_feedback",
            _ => request.FailureOutputTail.Count == 0 ? "no_changes" : "build_failed",
        };

        var (allowed, force) = await JobBudgetContextAsync(request).ConfigureAwait(false);

        bool Free(string worker, string? model) =>
            Routing.UnifiedRouteSelector.IsFreeModel(model) || catalog?.Get(worker).Billing == WorkerBilling.Free;
        var freeLoop = loop && Free(request.RepairedWorkerName, request.Model);
        if (freeLoop)
            allowed = allowed.Where(name => Free(name, string.Equals(name, request.RepairedWorkerName,
                StringComparison.OrdinalIgnoreCase) ? request.Model : null)).ToArray();

        async Task<PolicyChoice> ChooseAsync(
            int rung, int attempt, string planned, string? plannedModel = null, string? plannedEffort = null,
            IReadOnlyList<string>? excluded = null)
        {
            var choice = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Repair, request.JobId, request.SubtaskId, attempt, rung, planned, plannedModel, plannedEffort,
                    allowed, force, RouteReasons.Repair, excluded, request.Kind),
                ct).ConfigureAwait(false);
            if (choice.Proceed && freeLoop && !Free(choice.Route.Worker, choice.Route.Model))
                choice = choice with { Proceed = false, StopReason = "stuck_loop: no eligible free recovery route" };
            if (!choice.Proceed && choice.StopReason is not null)
            {
                run.Stops.Add($"rung {rung} stopped: {choice.StopReason}");
                log?.LogInformation("Repair of {Target} in job {JobId}: rung {Rung} stopped: {Reason}",
                    target, request.JobId, rung, choice.StopReason);
            }
            return choice;
        }

        // Before any model: the repository's own fix command, when the failure is of a kind it can fix.
        if (await DeterministicFixAsync(request, target, trigger, run, o, log, ct).ConfigureAwait(false) is { } fixedCommit)
            return Succeeded(run, fixedCommit);
        if (run.Damage is not null)
            return Damaged(run);

        // Rung 1: the cheap worker, plus an optional cross-model cheap attempt when configured.
        var rung1Name = request.RepairedWorkerName;
        var attemptedRung1 = new List<string>();
        // It was already sent back in its own session and changed nothing: one more turn would be the same.
        var gaveUp = request.Kind == RepairKind.SubtaskNoChanges
            && (await FailureReasonAsync(request, ct).ConfigureAwait(false))?.StartsWith(WorkerFailures.NoChangesConfirmed, StringComparison.Ordinal) == true;
        var deniedRung1 = new List<string>();
        RepairValue? skippedBy = null;
        string? cause = null;
        for (var attempt = 1; ; attempt++)
        {
            var excluded = attempt > o.Repair.Rung1Attempts ? attemptedRung1 : deniedRung1;
            if (request.Sides is { Count: > 0 } sides)
                excluded = [.. excluded.Union(sides.Select(s => s.Worker), StringComparer.OrdinalIgnoreCase)];
            if (gaveUp)
                excluded = [.. excluded.Union([request.RepairedWorkerName], StringComparer.OrdinalIgnoreCase)];
            // The model and effort belong to the worker that was repaired: another worker plans without them.
            var repaired = string.Equals(rung1Name, request.RepairedWorkerName, StringComparison.OrdinalIgnoreCase);
            Task<PolicyChoice> ChooseRung1Async(IReadOnlyList<string> without) => ChooseAsync(
                1, attempt, rung1Name, repaired ? request.Model : null, repaired ? request.Effort : null,
                without.Count > 0 ? without : null);

            // The repair left the worker that failed for another one: it only comes back when there is no other.
            var leftOriginal = attempt > 1 && o.Repair.CrossModelRung1 && ModelPolicy.NeedsAnotherWorker(request.Kind)
                && !attemptedRung1.Contains(request.RepairedWorkerName, StringComparer.OrdinalIgnoreCase);
            var choice = await ChooseRung1Async(leftOriginal ? [.. excluded, request.RepairedWorkerName] : excluded).ConfigureAwait(false);
            if (leftOriginal && choice is { Proceed: false, StopReason: null })
                choice = await ChooseRung1Async(excluded).ConfigureAwait(false);
            if (!choice.Proceed)
            {
                skippedBy = choice.Value is { SkipRung1: true } ? choice.Value : null;
                break;
            }

            rung1Name = choice.Route.Worker;
            run.RungUsed = 1;
            var outcome = await RunAttemptAsync(
                request, target, trigger, 1, attempt, choice.Route, workers.Find(rung1Name), run, o, log, ct, choice.Value).ConfigureAwait(false);
            if (outcome.Commit is not null)
                return Succeeded(run, outcome.Commit);
            if (run.Damage is not null)
                return Damaged(run);
            if (outcome.NoChanges)
                return NothingToChange(run, outcome.Said);
            if (loop)
                run.Halted = true;
            if (run.Halted)
                break;
            if (!attemptedRung1.Contains(rung1Name, StringComparer.OrdinalIgnoreCase))
                attemptedRung1.Add(rung1Name);
            if (outcome.Reason?.StartsWith(WorkerFailures.Denied, StringComparison.OrdinalIgnoreCase) == true
                && !deniedRung1.Contains(rung1Name, StringComparer.OrdinalIgnoreCase))
                deniedRung1.Add(rung1Name);
            if (outcome.Reason == WorkerFailures.ClaudeLoginExpired)
            {
                cause = outcome.Reason;
                break;
            }
        }

        // Rung 2: the escalation worker. Without a login, every other Claude call would be refused the same way.
        var escalated = false;
        for (var attempt = 1; cause is null && !run.Halted; attempt++)
        {
            var choice = await ChooseAsync(2, attempt, escalation.Name).ConfigureAwait(false);
            if (!choice.Proceed)
            {
                if (choice.StopReason == WorkerFailures.ClaudeLoginExpired)
                    cause = choice.StopReason;
                break;
            }

            run.ClaudeCalls++;
            if (!escalated)
            {
                escalated = true;
                if (o.Repair.Rung1Attempts > 0)
                    await AppendAsync(request, JobEventTypes.EscalationStarted, new EscalationStarted(target, 1, 2, choice.Route.Worker, skippedBy)).ConfigureAwait(false);
            }

            run.RungUsed = 2;
            var selected = string.Equals(choice.Route.Worker, escalation.Name, StringComparison.OrdinalIgnoreCase)
                ? escalation : workers.Find(choice.Route.Worker);
            var outcome = await RunAttemptAsync(request, target, trigger, 2, attempt, choice.Route, selected, run, o, log, ct).ConfigureAwait(false);
            if (loop)
                run.Halted = true;
            if (outcome.Commit is not null)
                return Succeeded(run, outcome.Commit);
            if (run.Damage is not null)
                return Damaged(run);
            if (outcome.NoChanges)
                return NothingToChange(run, outcome.Said);
            if (outcome.Reason == WorkerFailures.ClaudeLoginExpired)
                cause = outcome.Reason;
        }

        // Rung 3, when configured: two workers of different model families race on the subtask.
        var raced = run.Halted || loop ? null
            : await RaceAsync(request, target, trigger, run, allowed, force, o, log, ct).ConfigureAwait(false);
        if (run.Damage is not null)
            return Damaged(run);
        if (raced is not null)
            return Succeeded(run, raced);

        return new RepairOutcome(false, null, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, NeedsHuman, cause,
            BestCommit: run.Best is { IsStart: false, Check: not null } best ? best.Commit : null, LastReason: WhyStopped(run),
            DeadEnds: run.DeadEnds.Count == 0 ? null : run.DeadEnds);
    }

    /// <summary>
    /// Workers a swap may choose from and whether the job forces Claude calls: the request's own, else read from the job's
    /// created event (not necessarily its first: a job starts with its accepted event); without one (a repair outside a
    /// job stream), every registered worker is a candidate.
    /// </summary>
    private IEnumerable<string> AutomaticWorkers() => workers.Names.Where(n => WorkerDefaults.IsAutomatic(n, options.Value));

    private async Task<(IReadOnlyList<string> Allowed, bool Force)> JobBudgetContextAsync(RepairRequest request)
    {
        if (request.AllowedWorkers is { } known)
            return (known, request.ForceClaude ?? false);

        var events = await store.ReadAsync(request.JobId, 0, CancellationToken.None).ConfigureAwait(false);
        var createdEvent = events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated);
        if (createdEvent is not null)
        {
            var created = createdEvent.GetPayload<JobCreated>();
            return (created.AllowedWorkers, request.ForceClaude ?? created.ForceClaude);
        }
        return ([.. AutomaticWorkers()], request.ForceClaude ?? false);
    }

    /// <summary>
    /// The race after a failed escalation: the cheapest eligible worker of each of two model families (not the
    /// escalation worker, not a direct one) repairs the subtask, each on a branch of its own and in parallel (each attempt takes
    /// its process slot). They differ on purpose: the first goes on from the best commit of the repair (the branch as it is, without
    /// one) with the smallest fix, and the second starts over from where the repair began, by another way than the ones that failed.
    /// A contestant whose work passes the verification can win; with two,
    /// the race judge's ranking decides (tests left alone, then the smaller diff, then the lower cost). The winner's commit
    /// becomes the tip of the repaired branch. Null when there is no race (off, not a subtask, fewer than two families,
    /// a contestant refused by the budget) or no contestant passed.
    /// </summary>
    private async Task<string?> RaceAsync(
        RepairRequest request, string target, string trigger, RunState run, IReadOnlyList<string> allowed, bool force,
        CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        if (!o.Repair.RaceAfterRung2 || request.SubtaskId is null || catalog is null)
            return null;

        IReadOnlyList<string> pool = allowed.Count > 0 ? allowed : [.. AutomaticWorkers()];
        var (eligible, _) = await catalog.EligibleAsync(pool, force, ct).ConfigureAwait(false);
        var picks = RaceRoster.Pick(eligible
            .Where(e => !e.Direct && !string.Equals(e.Name, escalation.Name, StringComparison.OrdinalIgnoreCase)
                && FreeCallScope.Current?.RouteBalance(o, e.Name, null)?.Allowed != false
                && workers.Find(e.Name) is not null)
            .ToList(), 2);
        if (picks is null)
        {
            log?.LogInformation("Repair of {Target} in job {JobId}: no race, fewer than two model families are eligible.", target, request.JobId);
            return null;
        }
        if (budget is not null)
        {
            foreach (var pick in picks)
            {
                var decision = await budget.CheckWorkerAsync(pick.Name, [pick.Name], request.JobId, request.SubtaskId, force, ct).ConfigureAwait(false);
                if (decision.Action == BudgetAction.Allow)
                    continue;
                log?.LogInformation("Repair of {Target} in job {JobId}: no race, the budget refuses {Worker}.", target, request.JobId, pick.Name);
                return null;
            }
        }

        var tip = await worktrees.ResolveCommitAsync(request.RepoPath, request.Branch, ct).ConfigureAwait(false);
        if (tip is null)
            return null;
        var best = run.Best is { IsStart: false } kept ? kept : null;
        // The base of the job would not have the work of the subtasks this one depends on.
        var clean = run.Start ?? tip;
        string[] starts = [best?.Commit ?? tip, clean];

        await AppendAsync(request, JobEventTypes.EscalationStarted,
            new EscalationStarted(target, 2, RaceRung, string.Join('+', picks.Select(p => p.Name)))).ConfigureAwait(false);
        var branches = picks.Select((_, i) => $"{request.Branch}-race-{i + 1}").ToList();
        // The contestants read the same earlier job as the ladder: it is recalled once per repair.
        var similarJob = SimilarJobAsync(request, run, ct);
        List<RunState> runs =
        [
            new(best?.Tail ?? run.LastOutput)
            {
                SimilarJob = similarJob, Racing = true,
                Style = "Make the smallest surgical fix that solves the cause: keep the approach that is already in the working copy.",
            },
            new(clean == tip ? run.LastOutput : request.FailureOutputTail)
            {
                SimilarJob = similarJob, Racing = true,
                Style = "Solve it by a clean alternative approach, different from the ones already tried, changing only what it needs.",
            },
        ];
        // Only the one that starts over hears of the approaches that failed: the other goes on with one of them.
        runs[1].DeadEnds.AddRange(run.DeadEnds);
        runs.ForEach(r => r.Said.AddRange(run.Said));
        try
        {
            for (var i = 0; i < branches.Count; i++)
                await worktrees.CreateBranchAsync(request.RepoPath, branches[i], starts[i], ct).ConfigureAwait(false);

            var attempts = picks.Select((pick, i) => RunAttemptAsync(
                request with { Branch = branches[i] }, target, trigger, RaceRung, i + 1,
                new RouteResolution("repair", pick.Name, null, null, pick.Name, null, null, RouteReasons.RepairRace),
                workers.Find(pick.Name), runs[i], o, log, ct)).ToList();
            await Task.WhenAll(attempts).ConfigureAwait(false);

            var passed = new List<RaceCandidate>();
            Func<string, bool> isTest;
            try
            {
                isTest = TestFilePatterns.Matcher(RepoConfig.Load(request.RepoPath)?.TestFilePatterns);
            }
            catch (InvalidDataException)
            {
                isTest = TestFilePatterns.Matcher(null);
            }
            var mayChange = (await JobAsync(request.JobId, ct).ConfigureAwait(false)).Job?.TestsMayChange;
            for (var i = 0; i < picks.Count; i++)
            {
                if (attempts[i].Result.Commit is not { } commit)
                    continue;
                // Measured from the same commit, whatever each one started from.
                var diff = await worktrees.DiffAsync(request.RepoPath, clean, commit, ct).ConfigureAwait(false);
                var report = TestGuard.Analyze(
                    await worktrees.DiffNameStatusAsync(request.RepoPath, clean, commit, ct).ConfigureAwait(false), "", isTest,
                    mayChange: mayChange);
                passed.Add(new RaceCandidate(commit, picks[i].Name, branches[i], null, ChangedLines(diff), runs[i].CostUsd, i,
                    report.TouchesExistingTests));
            }
            if (passed.Count == 0)
                return null;

            // The candidate's id is its commit.
            var winner = RaceJudge.Rank(passed)[0];
            await worktrees.MoveBranchAsync(request.RepoPath, request.Branch, winner.SubtaskId, ct).ConfigureAwait(false);
            run.RungUsed = RaceRung;
            log?.LogInformation("Repair of {Target} in job {JobId}: the race went to {Worker} ({Passed} of {Count} passed).",
                target, request.JobId, winner.Worker, passed.Count, picks.Count);
            return winner.SubtaskId;
        }
        finally
        {
            run.DeadEnds.AddRange(runs.SelectMany(r => r.DeadEnds).Except(run.DeadEnds).ToList());
            foreach (var r in runs)
            {
                if (r.Tokens is not null)
                    run.Tokens = run.Tokens is null ? r.Tokens : run.Tokens.Add(r.Tokens);
                run.CostUsd += r.CostUsd;
                run.Damage ??= r.Damage;
                run.LastReason = r.LastReason ?? run.LastReason;
                if (!ReferenceEquals(r.LastOutput, run.LastOutput) && r.LastOutput.Count > 0)
                    run.LastOutput = r.LastOutput;
            }
            foreach (var branch in branches)
            {
                try
                {
                    await worktrees.DeleteBranchAsync(request.RepoPath, branch, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    log?.LogWarning(e, "Could not delete the race branch {Branch}.", branch);
                }
            }
        }
    }

    private static int ChangedLines(string diff) => diff.Split('\n').Count(line =>
        (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
        || (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal)));

    private static RepairOutcome Succeeded(RunState run, string commit) =>
        new(true, commit, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, null);

    private static RepairOutcome NothingToChange(RunState run, string? why) =>
        new(true, null, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, null,
            LastReason: why, NoChanges: true, DoneOutside: run.DoneOutside);

    /// <summary>
    /// The repair ends there: another attempt would neither bring the user's file back nor be a reason to hide the change.
    /// </summary>
    private static RepairOutcome Damaged(RunState run) =>
        new(false, null, run.RungUsed, run.ClaudeCalls, run.LastOutput, run.Tokens, run.CostUsd, run.EscalationCostUsd, NeedsHuman, run.Damage,
            OriginalsChanged: true, LastReason: WhyStopped(run));

    private static string? WhyStopped(RunState run)
    {
        var why = run.LastReason is { } last ? run.Stops.Prepend(last) : run.Stops;
        var text = string.Join("; ", why);
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Runs the fix command on the branch and verifies again; returns the verified commit, or null when there is no
    /// command, it changed nothing or the verification still fails (the branch then goes back to where it was).
    /// Recorded as a repair of rung 0 by <see cref="FixCommands.WorkerName"/>, with no tokens and no cost.
    /// </summary>
    private async Task<string?> DeterministicFixAsync(
        RepairRequest request, string target, string trigger, RunState run, CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        if (!o.Repair.DeterministicFix || string.IsNullOrWhiteSpace(request.VerifyCommand)
            || request.Kind is not (RepairKind.SubtaskBuild or RepairKind.IntegrationTest))
            return null;
        RepoConfig? repoConfig;
        try
        {
            repoConfig = RepoConfig.Load(request.RepoPath);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        var command = FixCommands.Resolve(request.RepoPath, repoConfig, o.Repair, request.ChangedFiles, out var autoDetected);
        // The autodetected dotnet format only fixes style; the repository's own command runs for any failure.
        if (command is null || (autoDetected && !FixCommands.LogAsksForFormat(request.FailureOutputTail)))
            return null;

        using var span = CapatazTelemetry.StartRepair(request.JobId, request.SubtaskId, target, 0, 1, FixCommands.WorkerName);
        var taskId = "repair-" + Guid.CreateVersion7().ToString("N");
        var worktree = paths.TaskWorktree(taskId);
        var verifyPath = paths.VerifyWorktree(taskId);
        await AppendAsync(request, JobEventTypes.RepairStarted, new RepairStarted(target, 0, 1, FixCommands.WorkerName, trigger)).ConfigureAwait(false);
        var startedAt = _clock.GetTimestamp();
        string? commit = null;
        string? reason = null;
        var cancelled = false;
        var created = false;
        string? before = null;
        var moved = false;
        var originals = new LinkedOriginals();
        IDisposable? lease = null;
        try
        {
            if (slots is not null)
                lease = await slots.AcquireAsync(ct).ConfigureAwait(false);
            created = true;
            before = await worktrees.ResolveCommitAsync(request.RepoPath, request.Branch, ct).ConfigureAwait(false);
            await worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, worktree, request.Branch, ct).ConfigureAwait(false);
            WorktreeAssets.SyncAdoptedForWriting(request.RepoPath, worktree, o.PlainFolders, originals, ct);
            await using var environment = OpenEnvironment(worktree, repoConfig, log);
            if (WorktreeSetup.HasWork(repoConfig, forVerify: false))
            {
                var setup = await WorktreeSetup.RunAsync(
                    request.RepoPath, worktree, repoConfig!.CopyFiles, repoConfig.SetupCommand,
                    repoConfig.SetupTimeoutSeconds, _clock, ct, repoConfig.CopyDirectories).ConfigureAwait(false);
                if (!setup.Succeeded)
                    reason = $"worktree setup failed: {setup.Error}";
            }
            await worktrees.RecordIgnoredAsync(worktree, ct).ConfigureAwait(false);

            if (reason is null)
            {
                var ran = await ProcessRunner.RunAsync(
                    Shell.Command(command, worktree, FixCommands.Environment),
                    line => { PublishOutput(request, taskId, EventTypes.WorkerOutput, line); return ValueTask.CompletedTask; },
                    TimeSpan.FromSeconds(Math.Max(1, o.Repair.FixTimeoutSeconds)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                // The exit code says little (a linter exits non-zero for what it could not fix): what counts is the verification.
                if (ran.TimedOut)
                    reason = "fix command timed out";
                reason = originals.Damage() ?? reason;
            }

            // Whatever the command left is committed or thrown away, so the branch is clean for the next attempt.
            var committed = await worktrees.CommitAllAsync(worktree, $"capataz: fix command on {request.Branch}", ct).ConfigureAwait(false);
            moved = committed is not null;
            if (committed is null)
                reason ??= "no changes";
            else if (reason is null)
            {
                var verification = await verifier.VerifyAsync(
                    request.RepoPath, committed.Commit, verifyPath, request.VerifyCommand,
                    TimeSpan.FromSeconds(Math.Max(1, o.Repair.JobVerifyTimeoutSeconds)),
                    line => { PublishOutput(request, taskId, EventTypes.VerifyOutput, line); return ValueTask.CompletedTask; },
                    ct).ConfigureAwait(false);
                if (verification.Cancelled)
                    throw new OperationCanceledException(ct);
                if (verification.Passed)
                    commit = committed.Commit;
                else
                    reason = verification.TimedOut ? "verification timed out" : $"verification failed (exit {verification.ExitCode})";
            }
        }
        catch (Exception e) when (e is OperationCanceledException || ct.IsCancellationRequested)
        {
            reason = CancelledReason;
            cancelled = true;
            commit = null;
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            log?.LogWarning(e, "Fix command for {Branch} failed.", request.Branch);
            reason = $"fix command error: {e.Message}";
            commit = null;
        }
        finally
        {
            // Whatever it ended as: the setup command also runs in the worktree, and may be the one that fails.
            if (originals.Damage() is { } damage)
            {
                run.Damage = damage;
                reason = damage;
                commit = null;
            }
            try
            {
                // A fix that did not pass leaves the branch where it was: the model repairs the original work.
                if (commit is null && moved && before is not null)
                    await worktrees.ResetHardAsync(worktree, before, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Could not take the fix command's commit off {Branch}.", request.Branch);
            }
            try
            {
                if (created)
                    await worktrees.RemoveWorktreeAsync(request.RepoPath, worktree, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Could not remove fix worktree {Path}.", worktree);
            }
            finally
            {
                lease?.Dispose();
            }
        }

        var elapsedMs = (long)_clock.GetElapsedTime(startedAt).TotalMilliseconds;
        run.LastReason = reason;
        await AppendAsync(request, JobEventTypes.RepairFinished,
            new RepairFinished(target, 0, 1, commit is not null, FixCommands.WorkerName, null, null, elapsedMs, reason)).ConfigureAwait(false);
        log?.LogInformation("Fix command `{Command}` on {Target}: {Outcome}", command, target, commit is not null ? "verified" : reason);
        if (cancelled)
            throw new OperationCanceledException(ct);
        return commit;
    }

    private static WorktreeEnvironment? OpenEnvironment(string worktree, RepoConfig? config, ILogger? log) =>
        WorktreeEnvironment.Open(worktree, config, problem =>
        {
            log?.LogWarning("Repair worktree {Path}: {Problem}", worktree, problem);
            return ValueTask.CompletedTask;
        });

    /// <summary>
    /// Runs one attempt, emits its events and folds its cost into the run. Returns the verified commit (or null) and failure
    /// reason; <c>NoChanges</c> when it succeeded without one, with what the worker <c>Said</c>.
    /// </summary>
    private async Task<(string? Commit, string? Reason, bool NoChanges, string? Said)> RunAttemptAsync(
        RepairRequest request, string target, string trigger, int rung, int attempt,
        RouteResolution route, IWorker? worker, RunState run, CapatazOptions o, ILogger? log, CancellationToken ct,
        RepairValue? value = null)
    {
        var workerName = route.Worker;
        using var span = CapatazTelemetry.StartRepair(request.JobId, request.SubtaskId, target, rung, attempt, workerName);
        span?.SetTag("capataz.model", route.Model);
        await AppendAsync(request, JobEventTypes.RepairStarted, new RepairStarted(target, rung, attempt, workerName, trigger, route, value)).ConfigureAwait(false);
        var started = _clock.GetTimestamp();

        var originals = new LinkedOriginals();
        run.Attempted = null;
        var result = await ExecuteAsync(request, route, worker, run, originals, o, log, ct).ConfigureAwait(false);
        if (originals.Damage() is { } damage)
        {
            log?.LogError("Repair of {Target} in job {JobId} with {Worker}: {Damage}", target, request.JobId, workerName, damage);
            run.Damage = damage;
            result = result with { Commit = null, Reason = damage, NoChanges = false };
        }

        var elapsedMs = (long)_clock.GetElapsedTime(started).TotalMilliseconds;
        if (result.Tokens is not null)
            run.Tokens = run.Tokens is null ? result.Tokens : run.Tokens.Add(result.Tokens);
        if (rung == 2)
            run.EscalationCostUsd += result.CostUsd ?? 0m;
        else
            run.CostUsd += result.CostUsd ?? 0m;
        if (result.Output.Count > 0)
            run.LastOutput = result.Output;
        run.LastReason = result is { Said: { } why, Reason: not null } ? $"{result.Reason}: {why}" : result.Reason;
        run.DoneOutside = result is { NoChanges: true, DoneOutside: true };
        var succeeded = result.Commit is not null || result.NoChanges;
        if (!succeeded)
        {
            Heed(run, workerName, result);
            if (!result.Cancelled && DeadEndOf(workerName, ModelFamilies.Of(WorkerDefaults.Resolve(workerName, o), route.Model), run.Attempted, result) is { } deadEnd)
                run.DeadEnds.Add(deadEnd);
        }

        await AppendAsync(request, JobEventTypes.RepairFinished,
            new RepairFinished(target, rung, attempt, succeeded, workerName, result.Tokens, result.CostUsd, elapsedMs, result.Reason, result.Quota, result.Left, result.Said)).ConfigureAwait(false);
        log?.LogInformation("Repair of {Target} rung {Rung} attempt {Attempt} with {Worker}: {Outcome}",
            target, rung, attempt, workerName, succeeded ? "succeeded" : result.Reason);
        // Only now that the partial usage is in the log may the cancellation go up.
        if (result.Cancelled)
            throw new OperationCanceledException(ct);
        return (result.Commit, result.Reason, result.NoChanges, result.Said);
    }

    /// <summary>Keeps what a failed attempt said for the next prompt, and ends the ladder when another attempt would not help.</summary>
    private static void Heed(RunState run, string worker, AttemptResult result)
    {
        if (result.Said is { } said)
            run.Said.Add((worker, said));
        string? stop = null;
        if (result.NeedsFiles)
            stop = "the fix needs files outside the allowed list";
        else if (result.SaidNoChange && run.SaidNoChange.Add(worker) && run.SaidNoChange.Count == 2)
            stop = "two workers said nothing needs changing";
        if (stop is null)
            return;
        run.Halted = true;
        run.Stops.Add(stop);
    }

    /// <summary>
    /// What a failed attempt tried. Null for one that tried nothing: a provider that refused the call, or a worker that changed no
    /// file, which <see cref="RunState.Said"/> has.
    /// </summary>
    private static DeadEndEntry? DeadEndOf(
        string worker, string family, (IReadOnlyList<string> Files, string? Message)? attempted, AttemptResult result)
    {
        var reason = result.Reason ?? "failed";
        if (attempted is not { Files.Count: > 0 } did)
        {
            var ranOut = reason == "worker timed out" || FailureClassifier.Classify(reason).Class == FailureClass.StuckOrMaxSteps;
            return ranOut ? new DeadEndEntry(worker, family, "left no change", "", reason) : null;
        }
        var approach = $"changed {string.Join(", ", did.Files.Take(MaxApproachFiles))}"
            + (did.Files.Count > MaxApproachFiles ? $" and {did.Files.Count - MaxApproachFiles} more" : "");
        if (WorkerStatus.Parse(did.Message).Message?.ReplaceLineEndings(" ").Trim() is { Length: > 0 } said)
            approach += $" (\"{(said.Length > MaxApproachChars ? said[..MaxApproachChars] + "..." : said)}\")";
        var failures = FailureFingerprint.Extract(result.Output);
        return failures.Signatures.Count == 0
            ? new DeadEndEntry(worker, family, approach, "", reason)
            : new DeadEndEntry(worker, family, approach, failures.DigestHash, $"{failures.Describe()}, first: {failures.Signatures[0]}");
    }

    /// <summary>
    /// Compares what a failed build or test says now with the best attempt so far: a better one becomes the best, and the next
    /// attempt is told not to undo it. False when it got worse, and then the branch goes back to the best.
    /// </summary>
    private static bool Judge(RunState run, string commit, IReadOnlyList<string> output, bool whole = true)
    {
        if (run.Best is not { Check: null, Failures: { } before } best)
            return true;
        var now = FailureFingerprint.Extract(output);
        // Part of the tests can show that it got worse, never that it got better: the others did not run.
        if (!whole && !before.IsStrictlyBetterThan(now))
            return true;
        if (now.IsStrictlyBetterThan(before))
        {
            run.Best = new BestAttempt(commit, null, output, IsStart: false, Improved: true, now);
            run.Progress = (now.FailureCount < before.FailureCount
                    ? $"Verified progress: failures went from {before.FailureCount} to {now.FailureCount}."
                    : "Verified progress: it compiles now, and what is left is tests that fail.")
                + " Continue from this state and do NOT revert what is already fixed.";
            return true;
        }
        if (!before.IsStrictlyBetterThan(now))
        {
            run.Progress = null;
            return true;
        }
        run.Progress = $"The last attempt was undone because it made things worse ({before.Describe()} became {now.Describe()}). "
            + "The working copy is the state before it; the output above is from that attempt. Try something else.";
        return false;
    }

    /// <summary>
    /// An attempt that left no change, with what the worker said about it. A short quota notice is the reason itself: it is
    /// not the worker doing nothing.
    /// </summary>
    private static AttemptResult NothingChanged(string? finalMessage)
    {
        if (finalMessage is { Length: <= MaxQuotaNoticeChars }
            && FailureClassifier.Classify(finalMessage).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited)
            return AttemptResult.Fail(finalMessage.Trim());

        var report = WorkerStatus.Parse(finalMessage);
        var needs = report.Handoff?.Needs ?? [];
        var said = (report.NoChange ?? report.Partial ?? report.Message)?.ReplaceLineEndings(" ").Trim();
        // The paths go first: they are what is lost last when the text is cut.
        if (needs.Count > 0)
            said = $"needs {string.Join(", ", needs.Select(n => n.Subject))}" + (string.IsNullOrEmpty(said) ? "" : $" - {said}");
        if (said is { Length: > MaxSaidChars })
            said = said[..MaxSaidChars];
        return AttemptResult.Fail("no changes") with
        {
            Said = string.IsNullOrEmpty(said) ? null : said,
            SaidNoChange = report.NoChange is not null && !string.IsNullOrWhiteSpace(report.Message),
            NeedsFiles = needs.Count > 0,
            DoneOutside = report.DoneOutside,
        };
    }

    /// <summary>
    /// Takes out the misplaced files the repair emptied: most workers can write a file and none of them can delete one. Only what
    /// this repair was asked to move, and never a file that existed before the job, nor one that was already empty.
    /// </summary>
    private async Task RemoveEmptiedAsync(string worktree, string before, JobCreated job, IReadOnlyList<string> misplaced, CancellationToken ct)
    {
        var original = (await worktrees.ListFilesAsync(worktree, job.BaseCommit, ct).ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in misplaced.Where(p => !original.Contains(p)))
        {
            if (string.IsNullOrWhiteSpace(await worktrees.ReadFileAsync(worktree, before, path, ct).ConfigureAwait(false)))
                continue;
            var file = new FileInfo(Path.Combine(worktree, path));
            if (file is { Exists: true, LinkTarget: null, Length: <= 16 }
                && string.IsNullOrWhiteSpace(await File.ReadAllTextAsync(file.FullName, ct).ConfigureAwait(false)))
                file.Delete();
        }
    }

    private static async Task<string?> ReadPageAsync(string worktree, string path, CancellationToken ct)
    {
        var file = Path.Combine(worktree, path);
        return File.Exists(file) ? await File.ReadAllTextAsync(file, ct).ConfigureAwait(false) : null;
    }

    private async Task<AttemptResult> ExecuteAsync(
        RepairRequest request, RouteResolution route, IWorker? worker, RunState run, LinkedOriginals originals,
        CapatazOptions o, ILogger? log, CancellationToken ct)
    {
        var workerName = route.Worker;
        if (worker is null)
            return AttemptResult.Fail($"worker '{workerName}' is not available");
        if (await Privacy.DataScope.PassAsync(options.Value, workerName, route.Model ?? (worker as IWorkerDefaults)?.DefaultModel)
            .ConfigureAwait(false) is { } refusal)
            return AttemptResult.Fail(refusal);

        var taskId = "repair-" + Guid.CreateVersion7().ToString("N");
        var worktree = paths.TaskWorktree(taskId);
        var verifyPath = paths.VerifyWorktree(taskId);
        TokenUsage? tokens = null;
        decimal? cost = null;
        QuotaDelta? quota = null;
        IDisposable? lease = null;
        var started = false;
        string? before = null;
        string? tipBefore = null;
        IReadOnlyList<string> contract = [];
        // What is on the branch passed the contract guard, so it may stay there for the next attempt.
        var guarded = false;
        // With a check to compare by, what is on the branch is the best so far.
        var ranked = false;
        // The build or the test failed in more ways than before the attempt.
        var worse = false;
        try
        {
            // Auxiliary processes (repair, direct answer, critic) share a limited number of slots.
            if (slots is not null)
                lease = await slots.AcquireAsync(ct).ConfigureAwait(false);

            started = true;
            before = await worktrees.ResolveCommitAsync(request.RepoPath, request.Branch, ct).ConfigureAwait(false);
            await worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, worktree, request.Branch, ct).ConfigureAwait(false);
            tipBefore = before;
            WorktreeAssets.SyncAdoptedForWriting(request.RepoPath, worktree, o.PlainFolders, originals, ct);

            // Before any merge is started: the reset would drop it.
            var family = ModelFamilies.Of(WorkerDefaults.Resolve(workerName, o), route.Model);
            string? discarded = null;
            var takesOver = o.Repair.CleanCrossFamilyReset && run.Previous is { } last
                && !string.Equals(last.Family, family, StringComparison.OrdinalIgnoreCase);
            if (o.Repair.CleanCrossFamilyReset
                && run.Best is not { Improved: true }
                && run.Previous is { Base: { } start } previous
                && before is not null && before != start
                && !string.Equals(previous.Family, family, StringComparison.OrdinalIgnoreCase))
            {
                discarded = await worktrees.DiffAsync(worktree, start, before, ct).ConfigureAwait(false);
                await worktrees.ResetHardAsync(worktree, start, ct).ConfigureAwait(false);
                log?.LogInformation("Repair of {Branch} with {Worker}: reset from {From} to {To}.", request.Branch, workerName, before, start);
                before = start;
                if (run.BestBefore is { } bestBefore)
                {
                    run.Best = bestBefore;
                    if (bestBefore.Check is not null)
                        run.LastOutput = bestBefore.Tail;
                }
            }
            run.Previous = (family, before);
            run.Start ??= before;
            if (request is { Kind: RepairKind.CheckFindings, SubtaskId: null, FailedCheck: { } failedCheck } && before is not null)
                run.Best ??= new BestAttempt(before, failedCheck, request.FailureOutputTail, IsStart: true, Improved: false);
            else if (request.Kind is RepairKind.SubtaskBuild or RepairKind.IntegrationTest && !string.IsNullOrWhiteSpace(request.VerifyCommand) && before is not null)
                run.Best ??= new BestAttempt(before, null, request.FailureOutputTail, IsStart: true, Improved: false,
                    FailureFingerprint.Extract(request.FailureOutputTail));
            run.BestBefore = run.Best;

            IReadOnlyList<string> conflicts = [];
            if (request.Kind == RepairKind.IntegrationConflict && request.MergeBranch is not null)
                conflicts = await worktrees.StartMergeAsync(worktree, request.MergeBranch, ct).ConfigureAwait(false);

            var prompt = RepairPrompt.Build(request, conflicts, run.LastOutput,
                await SimilarJobAsync(request, run, ct).ConfigureAwait(false),
                await FailureReasonAsync(request, ct).ConfigureAwait(false),
                run.Said.Count == 0 ? null : run.Said.Select(s => $"{s.Worker}: {s.Text}").ToList(),
                DeadEndLedger.Render(run.DeadEnds),
                takesOver ? VerifiedState(run, before) : null,
                run.Style);
            if (discarded is not null)
                prompt += DiscardedAttempt(discarded);
            else if (run.Progress is { } progress)
                prompt += $"\n\n## Progress so far\n{progress}\n";
            var (job, subtasks, leftUndone) = await JobAsync(request.JobId, ct).ConfigureAwait(false);
            var attachments = await WorkspaceAttachments.ListAsync(workspaces, paths, job?.WorkspaceId, ct, job?.Kind,
                job?.RepoPath, job?.BaseCommit, log).ConfigureAwait(false);
            WorkspaceAttachments.CopyInto(worktree, attachments);
            if (WorkspaceAttachments.WorktreeNote(attachments) is { } note)
                prompt += $"\n\n{note}\n";
            // The repository's own setup (files to copy, install command) the worker expects in its worktree.
            RepoConfig? repoConfig;
            WorktreeEnvironment? opened;
            try
            {
                repoConfig = RepoConfig.Load(request.RepoPath);
                opened = OpenEnvironment(worktree, repoConfig, log);
            }
            catch (InvalidDataException e)
            {
                return AttemptResult.Fail($"worktree setup failed: {e.Message}");
            }
            await using var environment = opened;
            if (environment?.Note() is { } ownValues)
                prompt += $"\n\n{ownValues}\n";
            // Without them a repair undoes, or never learns, what the first worker was told about the engine.
            var kind = kinds.Resolve(JobKinds.Normalize(job?.Kind), repoConfig);
            if (kind.WorkerRules is { Length: > 0 } rules)
                prompt += $"\n\n## Rules for this kind of job\n{rules.TrimEnd()}\n- {DeclaredGaps.RepairRule}\n";
            RemotionEngine.GiveLook(prompt, worktree);
            var reports = request.SubtaskId is null && kind.WorkerRules is { Length: > 0 };
            if (reports)
            {
                if (leftUndone is not null)
                    prompt += $"\nBefore this repair a worker said this was left undone: {leftUndone.ReplaceLineEndings(" ")}\nSay it again only if it is still so after your change.\n";
                prompt += $"\n{WorkerStatus.Instruction}\n";
            }
            // The guard of a subtask's repair is the subtask's own: there the contract may belong to whoever is repaired.
            contract = request.SubtaskId is null ? kind.ContractOf(subtasks) ?? [] : [];
            // Taken now: whatever the worker stages or commits later, this is what the merge gave.
            var merged = conflicts.Count > 0 && contract.Count > 0
                ? await worktrees.StagedFilesAsync(worktree, p => ContractPlan.Matches(p, contract), ct).ConfigureAwait(false)
                : [];
            // Contract files both sides of the merge have: resolving their conflict never means deleting them.
            var conflictingContract = await FilesWithMarkersAsync(
                worktree, conflicts.Where(f => ContractPlan.Matches(f, contract)).ToList(), ct).ConfigureAwait(false);
            if (WorktreeSetup.HasWork(repoConfig, forVerify: false))
            {
                var setup = await WorktreeSetup.RunAsync(
                    request.RepoPath, worktree, repoConfig!.CopyFiles, repoConfig.SetupCommand,
                    repoConfig.SetupTimeoutSeconds, _clock, ct, repoConfig.CopyDirectories).ConfigureAwait(false);
                if (!setup.Succeeded)
                {
                    ct.ThrowIfCancellationRequested();
                    log?.LogWarning("Repair worktree setup for {Branch} failed: {Error}", request.Branch, setup.Error);
                    return AttemptResult.Fail($"worktree setup failed: {setup.Error}");
                }
            }
            await worktrees.RecordIgnoredAsync(worktree, ct).ConfigureAwait(false);

            var timeout = TimeSpan.FromSeconds(Math.Max(1, o.SubtaskTimeoutSeconds));
            var activities = new WorkerActivityParser(completedOnly: true);
            var detector = o.StuckDetection.Enabled ? new StuckDetector(o.StuckDetection, _clock) : null;
            // A repair changes files: the trajectory rule applies as on the subtask path (escalating only when it is on).
            var trajectory = new TrajectoryTracker(o.Trajectory, readOnly: false, _clock);
            using var stuckCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var commands = await jobMcp.CommandsAsync(request.JobId, ct).ConfigureAwait(false);
            var silent = false;
            Task TellAsync(DateTimeOffset? since)
            {
                silent = since is not null;
                return TellSilenceAsync(request, since, log);
            }
            WorkerResult work;
            var checkout = await CheckoutWatch.TakeAsync(request.RepoPath, ct).ConfigureAwait(false);
            try
            {
                await using (var workerLog = new WorkerLog(paths.WorkerLog(taskId), paths.WorkerStderrLog(taskId)))
                using (var calls = recorder?.Begin(request.JobId, taskId, request.SubtaskId, ToolCallSource.Repair, workerName))
                await using (var watch = detector is null
                    ? null
                    : new SilenceWatch(detector, _clock, () => calls?.IsToolRunning == true, TellAsync, stuckCts))
                {
                    try
                    {
                        work = await worker.RunAsync(
                            worktree, prompt, timeout,
                            async line =>
                            {
                                detector?.Observe(line);
                                await workerLog.WriteAsync(line).ConfigureAwait(false);
                                PublishOutput(request, taskId, EventTypes.WorkerOutput, line);
                                if (line.Stream == OutputStream.StdOut)
                                    calls?.Feed(line.Text);
                                // A quota notice is read while the repair still runs, as on the subtask path.
                                QuotaSignalParser.Report(health, workerName, route.Model, line.Text);
                                string? tripped = null;
                                if (line.Stream == OutputStream.StdOut && activities.Feed(line.Text) is { } activity)
                                {
                                    PublishActivity(request, taskId, activity);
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
                                if ((tripped ?? trajectory.TriggeredReason) is not null)
                                    try { stuckCts.Cancel(); } catch (ObjectDisposedException) { }
                            },
                            stuckCts.Token,
                            route.Model is null && route.Effort is null && commands is null
                                ? null
                                : new WorkerSettings(route.Model, route.Effort, Commands: commands)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested
                        && (detector?.TriggeredReason is not null || trajectory.TriggeredReason is not null))
                    {
                        work = new WorkerResult(-1, null, null, TimedOut: false, Cancelled: true, TimeSpan.Zero);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        // A worker that breaks is a failed attempt, so the ladder goes on.
                        log?.LogWarning(e, "Repair worker {Worker} failed on {Branch}.", workerName, request.Branch);
                        health?.RecordFailure(workerName, $"worker error: {e.Message}", route.Model);
                        return new AttemptResult(null, tokens, cost, quota, [], $"worker error: {e.Message}");
                    }
                }
            }
            finally
            {
                // Also after a worker that failed or timed out; not after a cancel.
                if (!ct.IsCancellationRequested)
                    await ReportCheckoutAsync(request, workerName, checkout, log, ct).ConfigureAwait(false);
            }
            tokens = work.Tokens;
            cost = work.EstimatedCostUsd;
            var said = reports ? WorkerStatus.Parse(work.FinalMessage) : null;
            // Without the line it said nothing, and the message comes back as it was.
            var left = said is null || said.Message == work.FinalMessage ? null : said.Partial ?? "";
            quota = work.Quota;
            ct.ThrowIfCancellationRequested();
            // No end of a task follows a repair, so the mark of the one that was stopped is taken off here.
            if (silent)
                await TellAsync(null).ConfigureAwait(false);
            // A worker that loops or goes mute is stopped; the attempt fails and the ladder goes on.
            if (work.LoopDetected && !ct.IsCancellationRequested)
                return new AttemptResult(null, tokens, cost, quota, [], work.FailureReason ?? WorkerFailures.Stuck);
            if ((detector?.TriggeredReason ?? trajectory.TriggeredReason) is { } stuckReason)
            {
                if (StuckDetector.IsSilence(stuckReason))
                {
                    health?.RecordFailure(workerName, stuckReason, route.Model);
                    return new AttemptResult(null, tokens, cost, quota, [], stuckReason);
                }
                health?.RecordFailure(workerName, WorkerFailures.Stuck, route.Model);
                return new AttemptResult(null, tokens, cost, quota, [], $"{WorkerFailures.Stuck}: {stuckReason}");
            }
            if (work.Cancelled)
                throw new OperationCanceledException(ct);
            if (work.TimedOut)
            {
                health?.RecordFailure(workerName, "worker timed out", route.Model);
                return new AttemptResult(null, tokens, cost, quota, [], "worker timed out");
            }
            if (work.FailureReason is not null)
            {
                health?.RecordFailure(workerName, work.FailureReason, route.Model);
                var failureReason = WorkerFailures.IsPermissionDenial(work.FailureReason)
                    ? $"{WorkerFailures.Denied}: {work.FailureReason}"
                    : work.FailureReason;
                return new AttemptResult(null, tokens, cost, quota, [], failureReason);
            }
            if (work.ExitCode == 0)
                health?.RecordSuccess(workerName, route.Model);
            // A repair stopped by the step limit still gets its partial work committed and verified: it may be enough,
            // and if not, the next attempt continues from it (or, after a cross-family reset, only reads its diff).

            WorkspaceAttachments.CopyRequested(worktree);
            string commit;
            IReadOnlyList<string>? syncedFiles = null;
            if (conflicts.Count > 0)
            {
                var unresolved = await FilesWithMarkersAsync(worktree, conflicts, ct).ConfigureAwait(false);
                if (unresolved.Count > 0)
                    return new AttemptResult(null, tokens, cost, quota, [$"conflict markers remain in: {string.Join(", ", unresolved)}"], "conflict markers remain");
                if (await ConflictTamperAsync(request, worktree, before, contract, conflicts, conflictingContract, ct).ConfigureAwait(false) is { } tamper)
                    return new AttemptResult(null, tokens, cost, quota, [tamper], tamper);
                // Only the files in conflict are for the repair to resolve: any other contract file goes back to the merge's.
                var restored = await worktrees.StageAndRestoreAsync(worktree, merged, ct).ConfigureAwait(false);
                if (restored.Count > 0)
                    await AppendAsync(request, EventTypes.ContractGuarded, new ContractGuarded(restored)).ConfigureAwait(false);
                commit = await worktrees.CommitMergeAsync(worktree, $"capataz: resolve merge of {request.MergeBranch}", ct).ConfigureAwait(false);
                guarded = true;
            }
            else
            {
                // What the worker committed by itself becomes pending again, to go through the guard. Not during a merge, even
                // one without conflicts: it would lose its second parent.
                if (contract.Count > 0 && before is not null && request.Kind != RepairKind.IntegrationConflict
                    && await worktrees.ResolveCommitAsync(worktree, "HEAD", ct).ConfigureAwait(false) != before)
                    await worktrees.ResetSoftAsync(worktree, before, ct).ConfigureAwait(false);
                if (job is not null && before is not null && request.Misplaced is { Count: > 0 } misplaced)
                    await RemoveEmptiedAsync(worktree, before, job, misplaced, ct).ConfigureAwait(false);
                var committed = await worktrees.CommitAllAsync(worktree, $"capataz: repair {request.Branch}", ct).ConfigureAwait(false)
                    ?? await OwnMergeAsync(request, worktree, before, ct).ConfigureAwait(false);
                if (committed is null)
                {
                    if (work.StepLimitHit)
                        return new AttemptResult(null, tokens, cost, quota, [], WorkerFailures.MaxSteps);
                    var nothing = NothingChanged(work.FinalMessage) with { Tokens = tokens, CostUsd = cost, Quota = quota };
                    // The rule of the first run, for a subtask that changed nothing. With work on the branch (an earlier
                    // attempt's, or the worker's own commit), and for every other kind, the verification decides.
                    if (request.Kind == RepairKind.SubtaskNoChanges && nothing is { SaidNoChange: true, NeedsFiles: false }
                        && work.ExitCode == 0 && !run.Racing
                        && await worktrees.ResolveCommitAsync(worktree, "HEAD", ct).ConfigureAwait(false) == run.Start)
                        return nothing with { Reason = null, NoChanges = true };
                    return nothing;
                }
                if (contract.Count > 0 && before is not null)
                {
                    (committed, var tamper) = await GuardContractAsync(request, worktree, before, committed, contract, ct).ConfigureAwait(false);
                    if (tamper is not null)
                        return new AttemptResult(null, tokens, cost, quota, [tamper], tamper);
                    guarded = true;
                }
                if (dependencySync is not null)
                {
                    var sync = await dependencySync.SyncAndCommitAsync(
                        worktree, committed,
                        line => { PublishOutput(request, taskId, EventTypes.WorkerOutput, line); return ValueTask.CompletedTask; },
                        ct).ConfigureAwait(false);
                    var failedSync = sync.Runs.FirstOrDefault(r => !r.Succeeded);
                    if (failedSync is not null)
                        log?.LogWarning("Lockfile sync `{Command}` in '{Dir}' failed (exit {Exit}).", failedSync.Command, failedSync.Directory, failedSync.ExitCode);
                    committed = sync.Commit;
                    syncedFiles = sync.SyncedFiles;
                }
                commit = committed.Commit;
                if (request.Kind == RepairKind.SubtaskNoChanges && before is not null)
                {
                    var repairDiff = await worktrees.DiffAsync(worktree, before, commit, ct).ConfigureAwait(false);
                    if (TrivialDiffGuard.IsTrivialCommentOnlyDiff(repairDiff))
                    {
                        await worktrees.ResetHardAsync(worktree, before, ct).ConfigureAwait(false);
                        return new AttemptResult(null, tokens, cost, quota, [], "trivial no-op diff (comment/whitespace only)");
                    }
                }
            }
            run.Attempted = (before is null ? conflicts : await worktrees.ChangedFilesAsync(worktree, before, commit, ct).ConfigureAwait(false),
                work.FinalMessage);

            if (string.IsNullOrWhiteSpace(request.VerifyCommand))
            {
                ranked = true;
                return new AttemptResult(commit, tokens, cost, quota, [], null, Left: left);
            }

            // The worker must not pass by editing or switching off the tests: a skip or a removed assertion fails the
            // attempt, and an existing test it changed goes back to its base version for the verification.
            TestOverlay? overlay = null;
            // A conflict repair is a merge of other branches' work: without the job's base there is nothing to compare with.
            var guardBase = request.BaseCommit ?? (request.Kind == RepairKind.IntegrationConflict ? null : before);
            // CI files and orphan lockfiles count as tampering too, unless the request asked for CI work.
            var protect = ProtectedFiles.For(o.ProtectedFiles, request.OriginalPrompt, syncedFiles);
            if ((o.TestGuard || protect is not null) && guardBase is not null)
            {
                var report = await TestGuard.InspectAsync(
                    worktrees, request.RepoPath, guardBase, commit,
                    o.TestGuard ? TestFilePatterns.Matcher(repoConfig?.TestFilePatterns) : _ => false, ct, protect,
                    job?.TestsMayChange).ConfigureAwait(false);
                if (report.Tampered)
                {
                    var described = TestGuard.Describe(report);
                    return new AttemptResult(null, tokens, cost, quota, [described], described);
                }
                overlay = report.Overlay(guardBase);
            }

            // The report of a check is one JSON: its tail says nothing, so the next attempt reads the findings.
            var checkOutput = request.Kind == RepairKind.CheckFindings ? new StringBuilder() : null;
            ValueTask OnVerifyOutput(OutputLine line)
            {
                if (run.Best?.Check is not null && VerifierStageRunner.IsMarker(line.Text))
                {
                    checkOutput?.Clear();
                    return ValueTask.CompletedTask;
                }
                if (line.Stream == OutputStream.StdOut)
                    checkOutput?.Append(line.Text).Append('\n');
                PublishOutput(request, taskId, EventTypes.VerifyOutput, line);
                return ValueTask.CompletedTask;
            }

            var verifyTimeout = TimeSpan.FromSeconds(Math.Max(1, o.Repair.JobVerifyTimeoutSeconds));
            // A failed test in the integration is first re-checked against only the tests that failed: a still-failing
            // test ends the attempt without paying for the whole suite, and a pass still needs the complete command.
            var fastCommand = o.Repair.FailFastRepair && request.Kind == RepairKind.IntegrationTest
                ? TestImpact.NarrowToFailedTests(request.VerifyCommand, request.FailureOutputTail)
                : null;
            if (fastCommand is not null)
            {
                var fast = await verifier.VerifyAsync(
                    request.RepoPath, commit, verifyPath, fastCommand, verifyTimeout,
                    OnVerifyOutput, ct, overlay).ConfigureAwait(false);
                if (fast.Cancelled)
                    throw new OperationCanceledException(ct);
                if (!fast.Passed)
                {
                    var fastOutput = fast.OutputTail.TakeLast(Math.Max(1, o.Repair.OutputTailLines)).ToArray();
                    if (!fast.TimedOut && !fast.InstallFailed)
                        worse = !Judge(run, commit, fastOutput, whole: false);
                    return new AttemptResult(null, tokens, cost, quota, fastOutput,
                        fast.TimedOut ? "verification timed out" : $"verification failed (exit {fast.ExitCode})");
                }
            }

            var (verifyCommand, stagingDir) = CheckPipeline.Prepare(request.VerifyCommand, request.Frames);
            VerificationResult verification;
            try
            {
                verification = await verifier.VerifyAsync(
                    request.RepoPath, commit, verifyPath,
                    run.Best?.Check is null ? verifyCommand : VerifierStageRunner.Marked(verifyCommand), verifyTimeout,
                    OnVerifyOutput, ct, overlay).ConfigureAwait(false);
            }
            finally
            {
                CheckPipeline.DeleteDirectory(stagingDir);
            }
            if (verification.Cancelled)
                throw new OperationCanceledException(ct);
            var verified = verification.Passed;
            IReadOnlyList<CheckFinding> findings = [];
            if (checkOutput is not null && request.CheckParse == CheckStage.HyperFramesParse)
                (findings, verified) = await CheckFindings.ParseHyperFramesAsync(checkOutput.ToString(), request.PromoteWarnings,
                    path => ReadPageAsync(worktree, path, ct), verified, verification.TimedOut,
                    await ContractPreparer.SpokeAsync(store, request.JobId, ct).ConfigureAwait(false)).ConfigureAwait(false);
            else if (checkOutput is not null)
                findings = request.CheckParse != CheckStage.TypstParse ? CheckFindings.Parse(checkOutput.ToString(), request.PromoteWarnings)
                    : CheckFindings.ParseTypst(checkOutput.ToString(),
                        await worktrees.ListFilesAsync(request.RepoPath, commit, ct).ConfigureAwait(false), verification.Passed, verification.TimedOut) ?? [];
            // The stage says no with a blocking finding too, whatever the command's exit code.
            var passed = verified && (run.Best?.Check is null || findings.All(f => f.Severity != "blocking"));
            ranked = passed;
            IReadOnlyList<string> output = verification.OutputTail.Where(l => run.Best?.Check is null || !VerifierStageRunner.IsMarker(l)).TakeLast(Math.Max(1, o.Repair.OutputTailLines)).ToArray();
            if (checkOutput is not null && !passed)
            {
                var tail = output;
                output = CheckFindings.ForRepair(findings.Where(f => f.Rule != CheckFindings.UnreadableRule), tail);
                if (run.Best is { Check: { } bestCheck } best)
                {
                    var check = new CheckFinished(bestCheck.Stage, false, verification.ExitCode, verification.TimedOut,
                        (long)verification.Duration.TotalMilliseconds, findings, tail);
                    var (bestRun, now) = (new CheckRun(false, false, [bestCheck]), new CheckRun(false, false, [check]));
                    var order = CheckScore.Of(now).CompareTo(CheckScore.Of(bestRun));
                    ranked = order >= 0;
                    if (ranked)
                        run.Best = new BestAttempt(commit, check, output, IsStart: best.IsStart && order == 0, Improved: order > 0);
                    else
                        output = [.. best.Tail, CheckScore.Regression(bestRun, now)];
                }
            }
            if (!passed && !verification.TimedOut && !verification.InstallFailed)
                worse = !Judge(run, commit, output);
            return passed
                ? new AttemptResult(commit, tokens, cost, quota, output, null, Left: left)
                : new AttemptResult(null, tokens, cost, quota, output, verification.TimedOut ? "verification timed out"
                    : verification.Passed ? "verification failed (blocking findings)"
                    : $"verification failed (exit {verification.ExitCode})");
        }
        // Once the job is cancelled, whatever breaks (a killed git or worker process included) is the cancellation.
        catch (Exception e) when (e is OperationCanceledException || ct.IsCancellationRequested)
        {
            return new AttemptResult(null, tokens, cost, quota, [], CancelledReason, Cancelled: true);
        }
        catch (GitException e)
        {
            log?.LogWarning(e, "Repair attempt for {Branch} failed in git.", request.Branch);
            return new AttemptResult(null, tokens, cost, quota, [], $"git error: {e.Message}");
        }
        // A large file of the folder that could be neither copied nor linked, for one.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(e, "Repair attempt for {Branch} could not read or write its files.", request.Branch);
            return new AttemptResult(null, tokens, cost, quota, [], $"file error: {e.Message}");
        }
        finally
        {
            // However the attempt ended, a commit nobody guarded (the worker's own included) must not stay on the branch: the
            // next attempt would start from it, and the merge would deliver it.
            // The same for one the check found worse than what was there, or never got to see.
            var back = run.Best is { } kept && (kept.Check is null ? worse : !ranked) ? kept.Commit : contract.Count > 0 && !guarded ? before : null;
            if (back is not null)
            {
                try
                {
                    await worktrees.ResetHardAsync(worktree, back, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    log?.LogError(e, "Could not take the refused work of a repair off {Branch}.", request.Branch);
                }
            }
            try
            {
                // While the worktree has the branch checked out, git lets nobody else commit to it.
                if (request.Trail is { } trail && tipBefore is not null)
                {
                    await worktrees.SaveHeadAsync(worktree, CancellationToken.None).ConfigureAwait(false);
                    trail.Advance(tipBefore, await worktrees.BranchTipAsync(request.RepoPath, request.Branch, CancellationToken.None).ConfigureAwait(false));
                }
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Could not read the tip of {Branch} after a repair.", request.Branch);
            }
            try
            {
                if (started)
                    await worktrees.RemoveWorktreeAsync(request.RepoPath, worktree, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log?.LogWarning(e, "Could not remove repair worktree {Path}.", worktree);
            }
            finally
            {
                lease?.Dispose();
            }
        }
    }

    /// <summary>
    /// The merge a worker committed by itself, when there was no conflict to resolve; null when the branch did not move
    /// forward or does not have the other side.
    /// </summary>
    private async Task<CommitInfo?> OwnMergeAsync(RepairRequest request, string worktree, string? before, CancellationToken ct)
    {
        if (request is not { Kind: RepairKind.IntegrationConflict, MergeBranch: { } other } || before is null
            || await worktrees.ResolveCommitAsync(worktree, "HEAD", ct).ConfigureAwait(false) is not { } head || head == before
            || !await worktrees.IsAncestorAsync(worktree, before, head, ct).ConfigureAwait(false)
            || !await worktrees.IsAncestorAsync(worktree, other, head, ct).ConfigureAwait(false))
            return null;
        var files = await worktrees.ChangedFilesAsync(worktree, before, head, ct).ConfigureAwait(false);
        return files.Count > 0 ? new CommitInfo(head, files) : null;
    }

    /// <summary>
    /// Brings back the contract files the repair's commit changed unduly. Returns the commit to go on from, or, with the
    /// caller taking it off the branch, why the attempt fails: it had done nothing else.
    /// </summary>
    private async Task<(CommitInfo Commit, string? Tamper)> GuardContractAsync(
        RepairRequest request, string worktree, string before, CommitInfo committed, IReadOnlyList<string> contract, CancellationToken ct)
    {
        var report = await ContractGuard.InspectAsync(
            worktrees, request.RepoPath, before, committed.Commit, p => ContractPlan.Matches(p, contract), ct).ConfigureAwait(false);
        var read = ContextPacket.GitReader(request.RepoPath, before);
        var undue = await ContractGuard.UndueInRepairAsync(report, path => read(path, ct),
            async path => await File.ReadAllTextAsync(Path.Combine(worktree, path), ct).ConfigureAwait(false)).ConfigureAwait(false);
        if (undue.Count == 0)
            return (committed, null);

        await worktrees.RestoreFromCommitAsync(worktree, before, undue, ct).ConfigureAwait(false);
        var restored = await worktrees.CommitAllAsync(worktree, "restore contract files", ct).ConfigureAwait(false);
        await AppendAsync(request, EventTypes.ContractGuarded, new ContractGuarded(undue)).ConfigureAwait(false);
        var head = restored?.Commit ?? committed.Commit;
        if ((await worktrees.ChangedFilesAsync(worktree, before, head, ct).ConfigureAwait(false)).Count == 0)
            return (committed, $"contract tamper: the only change was to delete or empty {string.Join(", ", undue)}");
        return (new CommitInfo(head, [.. committed.Files.Except(undue, StringComparer.Ordinal)]), null);
    }

    /// <summary>
    /// Why a resolved conflict is refused: a contract file both sides had was deleted, or one in conflict lost its content.
    /// There is no merged version to bring back, so the attempt fails.
    /// </summary>
    private static async Task<string?> ConflictTamperAsync(
        RepairRequest request, string worktree, string? before, IReadOnlyList<string> contract, IReadOnlyList<string> conflicts,
        IReadOnlyList<string> onBothSides, CancellationToken ct)
    {
        var deleted = onBothSides.Where(f => !File.Exists(Path.Combine(worktree, f))).ToList();
        if (deleted.Count > 0)
            return $"contract tamper: deleted {string.Join(", ", deleted)}";

        var emptied = new List<string>();
        foreach (var path in conflicts.Where(f => ContractPlan.Matches(f, contract) && File.Exists(Path.Combine(worktree, f))))
        {
            var sides = new List<string?>();
            foreach (var side in new[] { before, request.MergeBranch }.OfType<string>())
                sides.Add(await ContextPacket.GitReader(request.RepoPath, side)(path, ct).ConfigureAwait(false));
            if (ContractGuard.EmptiedInConflict(sides, await File.ReadAllTextAsync(Path.Combine(worktree, path), ct).ConfigureAwait(false)))
                emptied.Add(path);
        }
        return emptied.Count > 0 ? $"contract tamper: emptied {string.Join(", ", emptied)}" : null;
    }

    private void PublishOutput(RepairRequest request, string taskId, string type, OutputLine line) =>
        hub?.Publish(StreamEvent.Transient(taskId, type, _clock.GetUtcNow(), new
        {
            stream = line.Stream == OutputStream.StdOut ? "stdout" : "stderr",
            line = line.Text,
        }, request.JobId, request.SubtaskId));

    // Serialized here with the plain web options: the payload keeps its null fields.
    private void PublishActivity(RepairRequest request, string taskId, WorkerActivity activity) =>
        hub?.Publish(StreamEvent.Transient(taskId, EventTypes.WorkerActivity, _clock.GetUtcNow(),
            JsonSerializer.SerializeToElement(activity, JsonSerializerOptions.Web), request.JobId, request.SubtaskId));

    /// <summary>What the working copy is, for a worker of another family than the one before it.</summary>
    private static string VerifiedState(RunState run, string? commit)
    {
        var at = commit is { Length: > 10 } ? commit[..10] : commit;
        if (run.Best is { IsStart: false } best && best.Commit == commit)
            return $"The working copy is at {at}, the best result of this repair so far: it has the work of an earlier attempt. Build on it.";
        return commit == run.Start
            ? $"The working copy is at {at}, as it was before this repair: no change of the attempts before you is in it."
            : $"The working copy is at {at}, with the changes of an earlier attempt of this repair.";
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

    private Task AppendAsync<T>(RepairRequest request, string type, T payload)
    {
        CapatazTelemetry.Record(type, payload);
        return AppendCoreAsync(request, type, payload);
    }

    /// <summary>
    /// Records what changed in the user's checkout since <paramref name="before"/>. Only a warning: it never ends a repair.
    /// </summary>
    private async Task ReportCheckoutAsync(
        RepairRequest request, string worker, CheckoutSnapshot? before, ILogger? log, CancellationToken ct)
    {
        if (before is null)
            return;
        try
        {
            if (await CheckoutWatch.TakeAsync(request.RepoPath, ct).ConfigureAwait(false) is { } after
                && CheckoutWatch.Changed(before, after) is { Count: > 0 } files)
            {
                await AppendAsync(request, EventTypes.CheckoutChanged,
                    new CheckoutChanged(worker, [.. files.Take(20)], files.Count, request.SubtaskId)).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            log?.LogWarning(e, "Could not check the checkout after the repair worker of {Branch}.", request.Branch);
        }
    }

    /// <param name="since">The last sign of life of a worker that went silent; null when it is not silent any more.</param>
    private async Task TellSilenceAsync(RepairRequest request, DateTimeOffset? since, ILogger? log)
    {
        try
        {
            await (since is { } last
                ? AppendAsync(request, EventTypes.WorkerSilent, new WorkerSilent(last))
                : AppendAsync(request, EventTypes.WorkerResumed, new WorkerResumed())).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Only a notice: the attempt and its idle limit go on.
            log?.LogWarning(e, "Could not record the silence of the repair worker of {Branch}.", request.Branch);
        }
    }

    private Task AppendCoreAsync<T>(RepairRequest request, string type, T payload) =>
        store.AppendAsync(request.JobId, type, payload, new EventScope(request.JobId, request.SubtaskId), CancellationToken.None);

    private sealed record AttemptResult(
        string? Commit, TokenUsage? Tokens, decimal? CostUsd, QuotaDelta? Quota, IReadOnlyList<string> Output, string? Reason,
        bool Cancelled = false, string? Left = null, string? Said = null, bool SaidNoChange = false, bool NeedsFiles = false,
        bool NoChanges = false, bool DoneOutside = false)
    {
        public static AttemptResult Fail(string reason) => new(null, null, null, null, [], reason);
    }

    /// <param name="IsStart">Nothing better than the commit the repair started from yet.</param>
    /// <param name="Improved">Its attempt left the check strictly better than the best before it.</param>
    /// <param name="Check">What the check said, in a repair of check findings; null when a build or a test decides.</param>
    /// <param name="Failures">What the build or the test failed with, in the other repairs with a command.</param>
    private sealed record BestAttempt(
        string Commit, CheckFinished? Check, IReadOnlyList<string> Tail, bool IsStart, bool Improved, FailureSignatureSet? Failures = null);

    private sealed class RunState(IReadOnlyList<string> initialOutput)
    {
        public int RungUsed;
        public int ClaudeCalls;
        public TokenUsage? Tokens;
        public decimal CostUsd;
        public decimal EscalationCostUsd;
        public IReadOnlyList<string> LastOutput = initialOutput;
        /// <summary>What the last attempt failed with, and why the policy refused a rung.</summary>
        public string? LastReason;
        public readonly List<string> Stops = [];
        /// <summary>The attempt that ended without a commit did what was asked outside the repository.</summary>
        public bool DoneOutside;
        /// <summary>What the attempts that changed nothing said, and who said nothing needs changing.</summary>
        public readonly List<(string Worker, string Text)> Said = [];
        public readonly HashSet<string> SaidNoChange = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>What the attempts that failed tried.</summary>
        public readonly List<DeadEndEntry> DeadEnds = [];
        /// <summary>What the attempt under way committed and its last message; null until it commits.</summary>
        public (IReadOnlyList<string> Files, string? Message)? Attempted;
        /// <summary>How a contestant of the race must go about it.</summary>
        public string? Style;
        /// <summary>No further attempt would help.</summary>
        public bool Halted;
        /// <summary>A contestant of the race: it only wins with a commit.</summary>
        public bool Racing;
        /// <summary>The branch's commit when the first attempt started.</summary>
        public string? Start;
        /// <summary>Model family of the last attempt and the branch's commit when it started.</summary>
        public (string Family, string? Base)? Previous;
        /// <summary>The best commit so far and what the check, the build or the test said of it.</summary>
        public BestAttempt? Best;
        /// <summary>What the next attempt is told of how the last one compared with <see cref="Best"/>.</summary>
        public string? Progress;
        /// <summary><see cref="Best"/> when the last attempt started.</summary>
        public BestAttempt? BestBefore;
        /// <summary>The earlier job like this one, recalled by the first attempt that needs it; shared by the race.</summary>
        public Task<string?>? SimilarJob;
        /// <summary>Set when an attempt changed a file of the user's folder (see <see cref="LinkedOriginals.Damage"/>).</summary>
        public string? Damage;
    }

    /// <summary>
    /// What a past job like this one fixed and failed, recalled once per repair (not per attempt), so the job gets a single
    /// <c>memory.injected</c> for it. Never fails the repair.
    /// </summary>
    private Task<string?> SimilarJobAsync(RepairRequest request, RunState run, CancellationToken ct) =>
        run.SimilarJob ??= recall.ForRepairAsync(
            request.JobId, request.RepoPath, string.Join('\n', request.FailureOutputTail), ct);
}
