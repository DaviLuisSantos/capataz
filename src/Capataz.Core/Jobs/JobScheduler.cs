using System.Runtime.CompilerServices;
using Capataz.Core.Git;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Routing;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <param name="Missing">
/// The subtasks that failed and the ones that needed them, when the rest of the plan ran to its end; null when nothing
/// failed or the failure stopped the whole job.
/// </param>
/// <param name="Plan">The plan as the job ended with it, when it changed; null when it did not.</param>
/// <param name="Integrated">The commit that already has the work of the completed subtasks; null when they are still to be merged.</param>
public sealed record ScheduleResult(
    bool Succeeded,
    bool Cancelled,
    IReadOnlyList<string> Completed,
    IReadOnlyList<string> Branches,
    string? FailureReason,
    string? FailureKind = null,
    string? FailureCause = null,
    string? FailureDetail = null,
    IReadOnlyList<string>? Missing = null,
    Plan? Plan = null,
    string? Integrated = null);

/// <summary>What the subtasks of a split job have besides the plan.</summary>
/// <param name="Recorded">The plan as the events have it, without the text of the issues added for the workers.</param>
/// <param name="Replanner">What lets the plan change while it runs; null when it does not change.</param>
/// <param name="Write">Asks a lead for new subtasks. Never throws, except when cancelled.</param>
/// <param name="Workers">Those a new subtask may name.</param>
/// <param name="Lane">Merges each subtask as it ends; the scheduler disposes it. Null leaves the merges for the end.</param>
/// <param name="Tell">Tells the worker of a subtask something without stopping it: the method, or null when it was not told.</param>
/// <param name="ShareWorkers">The lead named the workers, not a person or the caller: the free ones share the subtasks.</param>
public sealed record SwarmRun(
    Plan Recorded, Replanner? Replanner, Func<AmendmentAsk, CancellationToken, Task<AmendmentDraft>> Write, IReadOnlyCollection<string> Workers,
    MergeLane? Lane = null, Func<string, string, CancellationToken, Task<string?>>? Tell = null, bool ShareWorkers = false);

/// <summary>
/// Starts every subtask whose dependencies succeeded; a failed one takes down only the ones that need it. Concurrency is not limited here: the shared task queue does that.
/// A subtask that fails its build, or changes nothing without answering, is handed to the repair engine; if that fails
/// too, the subtask fails with reason <c>needs_human</c>. Subtasks of a question job are never repaired.
/// The subtask that owns the contract of a delivery only counts as succeeded once <see cref="ContractPreparer"/> ran on
/// its branch, so the ones that depend on it start from what it committed.
/// A subtask whose workers are all out of quota waits for the first one back, up to
/// <see cref="AdmissionOptions.MaxWaitHours"/>, while the others go on; once one of them fails, nobody waits any more.
/// A worker that went mute is swapped as one its provider refused; when nobody else can take over, it gets one more try.
/// An attempt a person asked to run again (<see cref="SubtaskRetryRegistry"/>) hands its partial work over in the same way, but
/// counts neither as a failure nor as a swap; a contestant of a race cannot be run again.
/// Does not write the job's terminal events.
/// </summary>
public sealed class JobScheduler(
    ISubtaskRunner runner,
    IEventStore store,
    IRepairEngine repair,
    IModelPolicy policy,
    IBudgetGuard budget,
    IWorkerCatalog catalog,
    IWorkerHealth health,
    WorktreeManager worktrees,
    IOptions<CapatazOptions> options,
    IQuotaReservations reservations,
    IScout scout,
    IDiffCritic waveCritic,
    WaveVerifier waveVerifier,
    IQuotaWeights quotaWeights,
    IRouteSelector selector,
    IRouteShadowSink shadowSink,
    IWorkspaceStore workspaces,
    DataPaths paths,
    IKindRegistry kinds,
    ContractPreparer contract,
    SubtaskRetryRegistry retries,
    TimeProvider time,
    TeamRoster teams,
    MemberPool members,
    TeamMailbox mailbox,
    QualityGateEngine gates,
    ResourceReservations resources,
    ILogger<JobScheduler> logger)
{
    private readonly IRouteSelector? _selector = selector;
    private readonly IRouteShadowSink? _shadowSink = shadowSink;
    private readonly WaveVerifier? _waveVerifier = waveVerifier;
    private readonly IScout? _scout = scout;
    private readonly IDiffCritic? _waveCritic = waveCritic;
    private readonly IModelPolicy _policy = policy;
    private readonly CapatazOptions _options = options?.Value ?? new CapatazOptions();
    private readonly ContextRoutingOptions _context = options?.Value.ContextRouting ?? new ContextRoutingOptions();
    private readonly IWorkspaceStore? _workspaces = workspaces;
    private readonly DataPaths? _paths = paths;

    /// <summary>The stops of the subtasks started before their job had a plan.</summary>
    private readonly ConditionalWeakTable<EarlySubtask, JobStops> _earlyStops = new();

    /// <param name="alreadySucceeded">Subtasks of a resumed job that finished before the interruption; they are not run again.</param>
    /// <param name="context">The earlier conversation of the thread, given to every subtask; null for a first job.</param>
    /// <param name="memory">The repository memory block (already formatted) given to every subtask; null when there is none.</param>
    /// <param name="continues">By subtask, the partial work a resumed job still has on its branches; null when it has none.</param>
    /// <param name="shutdown">Tells a shutdown, which keeps the partial work for the resume, from a cancel of the user, which deletes it.</param>
    /// <param name="swarm">Null when the plan runs as it is to the end.</param>
    /// <param name="maxParallel">Most subtasks that run at the same time, those waiting for quota apart; null = no limit of the job.</param>
    /// <param name="sessions">The block about the other sessions of the project given to every subtask; null when there is none.</param>
    public async Task<ScheduleResult> RunAsync(
        string jobId, Plan plan, JobCreated job, int timeoutSeconds, CancellationToken ct,
        IReadOnlyCollection<string>? alreadySucceeded = null, string? repoMap = null, string? context = null,
        string? memory = null, IReadOnlyCollection<EarlySubtask>? early = null,
        IReadOnlyDictionary<string, PriorAttempt>? continues = null, CancellationToken shutdown = default, int? maxParallel = null,
        SwarmRun? swarm = null, string? sessions = null)
    {
        var byId = plan.Subtasks.ToDictionary(s => s.Id);
        var topo = TopologicalOrder(plan);
        var branchOf = plan.Subtasks.ToDictionary(s => s.Id, s => BranchName(jobId, s.Id));
        var kind = kinds.Resolve(JobKinds.Normalize(job.Kind), null);
        var contractFiles = kind.ContractOf(plan.Subtasks.Count);
        var contractOwner = contractFiles is null ? null : ContractPlan.Owner(plan, contractFiles);

        // The parts of such a delivery are bound to its contract, and an atomic change is one part.
        if (contractFiles is not null || plan.Atomic || (plan.Subtasks.Count < 2 && swarm?.Replanner?.ShrinkOnly != true)
            || job.Question || job.Race is > 1)
            swarm = null;
        var recorded = swarm?.Recorded;
        var facts = new SwarmFacts();
        // By subtask, the work it goes on from: what a resumed job kept, then what a change to the plan sends back.
        var carried = new Dictionary<string, PriorAttempt>(continues ?? new Dictionary<string, PriorAttempt>());
        // Subtasks that ended and wait for what a lead writes.
        var asking = new Dictionary<Task<AmendmentDraft>, (string Id, ReplanDecision Decision, Attempt Attempt)>();
        // Subtasks that ended and are being merged.
        var landing = new Dictionary<Task<LaneMerge>, (string Id, SubtaskOutcome Outcome)>();
        var landed = new HashSet<string>();
        // By subtask, the commit its branch started from.
        var baseOf = new Dictionary<string, string>();
        await using var lane = swarm?.Lane;
        using var askingStop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var board = new SwarmBoard(plan, PriorityOrder(plan), alreadySucceeded);
        var gateRound = QualityGateProjection.Fold(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false)).ReviewRound;
        var gateAmendments = 0;
        TeamRoster.TeamRun? team = null;
        if (JobQueries.IsJobStream(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false)))
            team = await teams.AttachAsync(jobId, plan, board, ct).ConfigureAwait(false);
        var running = new Dictionary<Task<Attempt>, string>();
        var attemptTokens = new Dictionary<Task<Attempt>, string>();
        var outcomeTokens = new Dictionary<SubtaskOutcome, string>(ReferenceEqualityComparer.Instance);
        var stops = new JobStops { Shutdown = shutdown, Replanner = swarm?.Replanner, Spread = swarm?.ShareWorkers == true ? new FreeSpread() : null };
        var allStops = new List<JobStops> { stops };
        // Final messages of the subtasks that succeeded in this run, handed to their dependents.
        var reports = new Dictionary<string, string>();
        // Subtasks started while the plan was streamed, and kept by it, are already running.
        foreach (var started in early ?? [])
        {
            if (!board.IsPending(started.Subtask.Id))
                continue;
            started.SubtaskCount = plan.Subtasks.Count;
            if (_earlyStops.TryGetValue(started, out var earlyStops))
            {
                earlyStops.Shutdown = shutdown;
                allStops.Add(earlyStops);
            }
            running[started.Run] = started.Subtask.Id;
            if (await StartedAsync(started.Subtask).ConfigureAwait(false) is { } earlyToken)
            {
                attemptTokens[started.Run] = earlyToken;
                if (team is not null)
                    teams.Track(team, started.Subtask.Id, earlyToken, started.Cancellation, started.Run,
                        new(started.Subtask.Worker, branchOf[started.Subtask.Id], "member reassigned", started.Subtask.Files));
            }
        }
        // What the job answers for: the failure that stopped it or, without one, the first.
        JobFailure? failure = null;
        // Nothing else starts: the failure is of the whole job, not only of the subtasks that needed the one that failed.
        var stopped = false;
        var cancelled = false;

        // Wave checks (VerifyEachWave): a wave holding verifyAlone=false subtasks, other than the last one (the
        // integration checks that), is verified once all of its subtasks succeeded; later waves wait for that check.
        var levels = WaveVerifier.Levels(plan);
        var lastLevel = levels.Count == 0 ? 0 : levels.Values.Max();
        var waveCommand = string.IsNullOrWhiteSpace(job.BuildCommand) ? job.TestCommand : job.BuildCommand;
        var checkWaves = !_options.VerifyOnlyAtEnd && _options.VerifyEachWave && _waveVerifier is not null
            && !job.Question && job.Race is not > 1 && !string.IsNullOrWhiteSpace(waveCommand);
        var pendingChecks = checkWaves
            ? plan.Subtasks.Where(s => !s.VerifyAlone && levels[s.Id] < lastLevel).Select(s => levels[s.Id]).ToHashSet()
            : [];
        // The waves were counted on the first plan.
        if (pendingChecks.Count > 0)
            stops.Replanner = null;
        // A subtask may start only when every earlier wave that needs a check passed it.
        bool WavesCleared(string id) => pendingChecks.Count == 0 || !pendingChecks.Any(w => w < levels[id]);

        async Task<string?> StartedAsync(Subtask subtask)
        {
            var token = board.Claim(subtask.Id, subtask.Assignee ?? subtask.Id);
            if (token is null) return null;
            board.Start(subtask.Id, token);
            var scope = new EventScope(jobId, subtask.Id);
            await store.AppendAsync(jobId, JobEventTypes.SubtaskClaimed, new SubtaskClaimed(subtask.Id, subtask.Worker,
                token, board.Attempt(subtask.Id), subtask.Assignee ?? subtask.Id),
                scope, CancellationToken.None).ConfigureAwait(false);
            await store.AppendAsync(jobId, JobEventTypes.SubtaskProgress,
                new SubtaskProgress(subtask.Id, SubtaskExecutionStatus.InProgress, "Started by scheduler"),
                scope, CancellationToken.None).ConfigureAwait(false);
            return token;
        }

        async Task StopAsync(JobFailure cause, Func<string, string> reasonOf)
        {
            failure = cause;
            stopped = true;
            foreach (var id in topo.Where(board.IsPending).ToList())
                await SkipAsync(id, reasonOf(id)).ConfigureAwait(false);
        }

        // Only what needed the subtask goes with it, unless what failed is of the whole job.
        async Task FailAsync(string subtaskId, JobFailure cause)
        {
            var blocked = board.Fail(subtaskId);
            string ReasonOf(string id) => blocked.Contains(id) ? $"dependency {subtaskId} failed" : "job failed";
            if (StopsJob(subtaskId, cause, blocked))
            {
                await StopAsync(cause, ReasonOf).ConfigureAwait(false);
                return;
            }
            failure ??= cause;
            foreach (var id in topo.Where(blocked.Contains).ToList())
                await SkipAsync(id, ReasonOf(id)).ConfigureAwait(false);
        }

        // A question leaves no branch to resume from, no worker has money or budget left, everything builds on the contract, or a
        // wave that must be checked together lost a part of it.
        bool StopsJob(string subtaskId, JobFailure cause, IReadOnlyList<string> blocked) =>
            job.Question || plan.Atomic || cause.Kind is BudgetExceeded or PrivacyRefused or WorkerFailures.OutOfCredit || subtaskId == contractOwner
            || (pendingChecks.Count > 0 && blocked.Append(subtaskId).Any(id => !byId[id].VerifyAlone && pendingChecks.Contains(levels[id])));

        async Task SkipAsync(string subtaskId, string reason)
        {
            board.Skip(subtaskId);
            await store.AppendAsync(jobId, JobEventTypes.SubtaskSkipped, new SubtaskSkipped(subtaskId, reason),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        }

        async Task SucceedAsync(string subtaskId, SubtaskOutcome outcome)
        {
            if (outcomeTokens.TryGetValue(outcome, out var expectedToken))
            {
                if (!board.Succeed(subtaskId, expectedToken)) return;
            }
            else board.Succeed(subtaskId);
            if (!string.IsNullOrWhiteSpace(outcome.Report))
                reports[subtaskId] = outcome.Report;
            await store.AppendAsync(jobId, JobEventTypes.SubtaskCompleted,
                new SubtaskCompleted(subtaskId, outcome.TaskId, outcome.Commit, outcome.Report, outcome.ChangedFiles),
                new EventScope(jobId, subtaskId), CancellationToken.None).ConfigureAwait(false);
        }

        // A subtask counts as succeeded once it is merged: what depends on it starts from there.
        async Task LandAsync(string subtaskId, SubtaskOutcome outcome)
        {
            landed.Add(subtaskId);
            if (lane is null || stopped || cancelled || ct.IsCancellationRequested)
            {
                await SucceedAsync(subtaskId, outcome).ConfigureAwait(false);
                return;
            }
            var changed = outcome.ChangedFiles ?? [];
            var scope = ScopeWatch.Classify(plan, subtaskId, changed, running.Values.Contains);
            if (scope.Unowned.Count > 0)
                await NoticeAsync(new SwarmNotice(SwarmNotices.OutsideScope, subtaskId, scope.Unowned)).ConfigureAwait(false);
            if (scope.Overlaps.Count > 0)
                await NoticeAsync(new SwarmNotice(SwarmNotices.Overlap, subtaskId,
                    [.. scope.Overlaps.Values.SelectMany(f => f).Distinct()], [.. scope.Overlaps.Keys])).ConfigureAwait(false);
            if (stops.Replanner?.Reorder(plan, board, subtaskId, scope.Unowned) is { } reordered)
                await AmendAsync(reordered, null).ConfigureAwait(false);
            landing[lane.MergeAsync(byId[subtaskId], branchOf[subtaskId], changed, askingStop.Token)] = (subtaskId, outcome);
        }

        async Task LandedAsync(Task<LaneMerge> merge)
        {
            var (subtaskId, outcome) = landing[merge];
            landing.Remove(merge);
            var result = await merge.ConfigureAwait(false);
            if (outcomeTokens.TryGetValue(outcome, out var mergeToken) && board.AttemptId(subtaskId) != mergeToken)
                return;
            if (!result.Conflict)
            {
                await SucceedAsync(subtaskId, outcome).ConfigureAwait(false);
                await TellStaleAsync(subtaskId, outcome.ChangedFiles ?? []).ConfigureAwait(false);
                return;
            }
            if (cancelled || ct.IsCancellationRequested)
                return;
            if (stopped)
            {
                board.Fail(subtaskId);
                return;
            }
            var files = string.Join(", ", result.Files);
            await BlockAsync(subtaskId, BlockReasons.Conflict, files, kept: false, detail: result.Detail).ConfigureAwait(false);
            var why = $"its work conflicts with {(result.With.Count > 0 ? string.Join(", ", result.With) : "what was merged before")} in {files}"
                + " and could not be repaired";
            await FailAsync(subtaskId, new JobFailure($"subtask {subtaskId} failed: {why}", NeedsHuman, why, WithNote(why, result.Detail)))
                .ConfigureAwait(false);
        }

        // Only who takes it without stopping: for the others, the merge finds the problem.
        async Task TellStaleAsync(string subtaskId, IReadOnlyList<string> changed)
        {
            if (swarm?.Tell is not { } tell || stopped || cancelled)
                return;
            foreach (var (id, files) in ScopeWatch.Stale(plan, subtaskId, changed, running.Values.Contains))
            {
                try
                {
                    var text = $"Another worker of this job changed {string.Join(", ", files)} (\"{byId[subtaskId].Title}\") and its work is already "
                        + "accepted. Your copy does not have it. Go on with your task and keep your edits to those files small, so that both fit together.";
                    if (await tell(id, text, ct).ConfigureAwait(false) is { } method)
                        await NoticeAsync(new SwarmNotice(SwarmNotices.StaleBase, id, files, [subtaskId], method)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        logger?.LogWarning(ex, "Could not tell the subtask {SubtaskId} what changed", id);
                }
            }
        }

        Task NoticeAsync(SwarmNotice notice) =>
            store.AppendAsync(jobId, JobEventTypes.SwarmNotice, notice, new EventScope(jobId, null), CancellationToken.None);

        Task FailedAsync(string subtaskId, Attempt attempt)
        {
            var cause = attempt.UnderlyingReason ?? attempt.Outcome?.Reason ?? attempt.Error;
            return FailAsync(subtaskId, new JobFailure(
                $"subtask {subtaskId} failed: {attempt.Outcome?.Reason ?? attempt.Error ?? "unknown error"}",
                attempt.Kind, cause, attempt.Detail ?? cause));
        }

        // From here on the job runs the changed plan. Written first: a resumed job reads it from the events.
        async Task AmendAsync(PlanAmendment amendment, string? again)
        {
            var original = recorded!.Subtasks.ToDictionary(s => s.Id, s => s.Description);
            var written = amendment with
            {
                Replaced = [.. amendment.Replaced.Select(s => s with { Description = original.GetValueOrDefault(s.Id, s.Description) })],
            };
            await store.AppendAsync(jobId, JobEventTypes.PlanAmended, written, new EventScope(jobId, null), CancellationToken.None)
                .ConfigureAwait(false);
            swarm!.Replanner!.Record(amendment);
            recorded = PlanAmender.Apply(recorded, written);
            plan = PlanAmender.Apply(plan, amendment);
            byId = plan.Subtasks.ToDictionary(s => s.Id);
            topo = TopologicalOrder(plan);
            foreach (var s in amendment.Added)
                branchOf[s.Id] = BranchName(jobId, s.Id);
            board.Amend(plan, PriorityOrder(plan), again);
            if (team is not null) team.Plan = plan;
        }

        Task BlockAsync(string subtaskId, string reason, string asked, bool kept, LeadUsage? usage = null, string? detail = null) =>
            store.AppendAsync(jobId, JobEventTypes.SubtaskBlocked, new SubtaskBlocked(subtaskId, reason, asked, kept, usage, detail),
                new EventScope(jobId, null), CancellationToken.None);

        // The end of a subtask, seen by the replanner. False when the subtask ended as it would without one.
        async Task<bool> ReplanAsync(string subtaskId, Attempt attempt)
        {
            var outcome = attempt.Outcome;
            if (swarm is null || stops.Replanner is null || outcome is null || stopped || cancelled || ct.IsCancellationRequested)
                return false;
            if (attempt.Kind is BudgetExceeded or PrivacyRefused or WorkerFailures.OutOfCredit)
                return false;
            // The reason of a subtask nobody could repair is only that.
            var seen = outcome.Succeeded ? outcome : outcome with { Reason = attempt.UnderlyingReason ?? outcome.Reason };
            var decision = stops.Replanner.Decide(plan, board, subtaskId, seen);
            if (outcome.Succeeded && outcome.Handoff is { } handoff && outcome.Commit is { } commit)
                await RememberAsync(subtaskId, handoff, commit).ConfigureAwait(false);
            switch (decision.Action)
            {
                case ReplanAction.Amend when decision.Amendment!.Added.Count > 0:
                    await LandAsync(subtaskId, outcome).ConfigureAwait(false);
                    await AmendAsync(decision.Amendment, null).ConfigureAwait(false);
                    return true;
                case ReplanAction.Amend:
                    carried.Remove(subtaskId);
                    if ((outcome.Commit ?? outcome.PartialCommit) is not null)
                        carried[subtaskId] = new PriorAttempt(
                            byId[subtaskId].Worker, branchOf[subtaskId], decision.Trigger!, outcome.ChangedFiles ?? [], decision.Asked);
                    else
                        await DropBranchAsync(job.RepoPath, branchOf[subtaskId], subtaskId).ConfigureAwait(false);
                    await AmendAsync(decision.Amendment!, subtaskId).ConfigureAwait(false);
                    return true;
                case ReplanAction.Ask:
                    // New work it only found holds nobody back.
                    if (decision.Trigger == AmendmentTriggers.MissingTask)
                        await LandAsync(subtaskId, outcome).ConfigureAwait(false);
                    stops.Replanner.AskBegins();
                    asking[swarm.Write(
                        new AmendmentAsk(decision.Trigger!, decision.Asked, recorded!, board.Describe(), byId[subtaskId],
                            outcome.Commit ?? outcome.PartialCommit, attempt.Detail, baseOf.GetValueOrDefault(subtaskId),
                            DeadEndLedger.Render(outcome.DeadEnds)), askingStop.Token)] = (subtaskId, decision, attempt);
                    return true;
                case ReplanAction.Block:
                    await BlockAsync(subtaskId, decision.BlockReason!, decision.Asked, outcome.Succeeded).ConfigureAwait(false);
                    return false;
                default:
                    return false;
            }
        }

        async Task AnsweredAsync(Task<AmendmentDraft> answer)
        {
            var (subtaskId, decision, attempt) = asking[answer];
            asking.Remove(answer);
            AmendmentDraft draft;
            try
            {
                draft = await answer.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                draft = new AmendmentDraft(null, ex.Message);
            }
            var outcome = attempt.Outcome!;
            var over = stopped || cancelled || ct.IsCancellationRequested;
            PlanAmendment? amendment = null;
            var error = draft.Error;
            var subtasks = draft.Subtasks;
            if (!over && subtasks is not null)
                (amendment, error) = swarm!.Replanner!.Finish(plan, board, decision, subtaskId, subtasks, draft.Usage, swarm.Workers);
            if (outcome.Succeeded && !landed.Contains(subtaskId))
                await LandAsync(subtaskId, outcome).ConfigureAwait(false);
            if (amendment is not null)
            {
                await AmendAsync(amendment, null).ConfigureAwait(false);
                if (!outcome.Succeeded)
                    await DropBranchAsync(job.RepoPath, branchOf[subtaskId], subtaskId).ConfigureAwait(false);
                return;
            }
            if (!over)
                await BlockAsync(subtaskId, draft.NoLead ? BlockReasons.NoLead : BlockReasons.Invalid, decision.Asked, outcome.Succeeded,
                    draft.Usage, error).ConfigureAwait(false);
            if (outcome.Succeeded || cancelled || ct.IsCancellationRequested)
                return;
            if (stopped)
                board.Fail(subtaskId);
            else
                await FailedAsync(subtaskId, attempt).ConfigureAwait(false);
        }

        async Task RememberAsync(string subtaskId, WorkerHandoff handoff, string commit)
        {
            try
            {
                IReadOnlyList<string>? tree = null;
                await facts.AddAsync(subtaskId, handoff,
                    async path => (tree ??= await worktrees.ListFilesAsync(job.RepoPath, commit, ct).ConfigureAwait(false))
                        .Contains(path, StringComparer.OrdinalIgnoreCase),
                    () => worktrees.DiffAsync(job.RepoPath, baseOf.GetValueOrDefault(subtaskId, job.BaseCommit), commit, ct)).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(ex, "Could not confirm what the subtask {SubtaskId} reported", subtaskId);
            }
            catch (OperationCanceledException)
            {
                // The loop sees the cancel.
            }
        }

        // Completes when the job is cancelled, so the loop does not wait for runners that ignore the token.
        var cancelWake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => cancelWake.TrySetResult());

        // A resumed job keeps a contract subtask whose narration may have been cut short: its timeline is bound before
        // anything else starts (nothing runs when it already is).
        if (contractOwner is not null && board.Succeeded(contractOwner) && !job.Question && !ct.IsCancellationRequested)
        {
            var kept = await contract.RunAsync(jobId, job, branchOf[contractOwner], ct).ConfigureAwait(false);
            if (kept.Failure is { } narration && !ct.IsCancellationRequested)
            {
                await FailAsync(contractOwner, new JobFailure(
                    $"subtask {contractOwner} failed: {narration}", kept.FailureKind, narration, narration)).ConfigureAwait(false);
            }
        }

        if (lane is not null && alreadySucceeded is { Count: > 0 })
        {
            try
            {
                await lane.ResumeAsync([.. topo.Where(board.Succeeded).Select(id => (byId[id], branchOf[id]))], ct).ConfigureAwait(false);
                foreach (var (id, prior) in carried)
                {
                    if (lane.Tip is { } tip && await worktrees.MergeBaseAsync(job.RepoPath, prior.Branch, tip, ct).ConfigureAwait(false) is { } from)
                        baseOf[id] = from;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The loop sees the cancel.
            }
        }

        Action<string, string>? onMemberWoken = null;
        if (team is not null)
        {
            onMemberWoken = (wokenJobId, _) =>
            {
                if (wokenJobId == jobId)
                    team.Signal();
            };
            members.Woken += onMemberWoken;
        }
        try
        {
            while (true)
            {
            if (team is not null)
            {
                team.ResetSignal();
                if (!ReferenceEquals(team.Plan, plan))
                {
                    plan = team.Plan;
                    recorded = plan;
                    byId = plan.Subtasks.ToDictionary(s => s.Id);
                    topo = TopologicalOrder(plan);
                    levels = WaveVerifier.Levels(plan);
                    foreach (var task in plan.Subtasks) branchOf.TryAdd(task.Id, BranchName(jobId, task.Id));
                }
            }
            foreach (var stop in allStops)
                stop.ResetWake();
            if (!cancelled && ct.IsCancellationRequested)
                cancelled = true;
            if (cancelled)
            {
                foreach (var id in board.Pending)
                {
                    await SkipAsync(id, "job cancelled").ConfigureAwait(false);
                    if (!shutdown.IsCancellationRequested && carried.GetValueOrDefault(id) is { } unused)
                        await DropBranchAsync(job.RepoPath, unused.Branch, id).ConfigureAwait(false);
                }
            }

            // A wave whose subtasks all ended gets its check before anything after it starts.
            if (!stopped && !cancelled && pendingChecks.Count > 0)
            {
                foreach (var wave in pendingChecks.Order().ToList())
                {
                    var members = plan.Subtasks.Where(s => levels[s.Id] == wave).ToList();
                    if (!members.All(s => board.Ended(s.Id)))
                        continue;
                    pendingChecks.Remove(wave);
                    var checkedIds = members.Where(s => !s.VerifyAlone).Select(s => s.Id).ToList();
                    var waveFailure = await CheckWaveAsync(
                        jobId, job, wave, checkedIds.Select(id => branchOf[id]).ToList(), checkedIds, waveCommand!, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                        break;
                    if (waveFailure is null)
                        continue;
                    await StopAsync(new JobFailure(waveFailure, WaveVerifyFailed, null, null), _ => $"wave {wave + 1} failed its check")
                        .ConfigureAwait(false);
                    break;
                }
                // Cancelled during a check: the top of the loop skips what is pending.
                if (ct.IsCancellationRequested)
                    continue;
            }

            if (!stopped && !cancelled)
            {
                Task? previous = null;
                foreach (var id in board.Ready().Where(WavesCleared).ToList())
                {
                    // The rest starts when one of these ends or waits.
                    if (running.Count - allStops.Sum(s => s.Waiting) >= maxParallel)
                        break;
                    var s = byId[id];
                    if (s.Assignee == "captain") continue;
                    if (team?.TakePrior(id) is { } keptPrior) carried[id] = keptPrior;
                    var projectContext = await ProjectContextAsync(job, ct).ConfigureAwait(false);
                    var needs = TransitiveDependencies(s, byId);
                    var start = lane?.StartOf([.. topo.Where(needs.Contains)]) ?? new LaneStart(job.BaseCommit, [.. needs]);
                    // Work that goes on stays on the commit it began from.
                    if (carried.ContainsKey(id))
                        start = new LaneStart(baseOf.GetValueOrDefault(id, job.BaseCommit), [.. needs]);
                    baseOf[id] = start.Commit;
                    var request = new SubtaskRunRequest(
                        jobId, s, job.RepoPath, job.Prompt, job.BaseRef, start.Commit,
                        branchOf[id],
                        [.. MergeBranchesFor(s, byId, topo, branchOf).Where(b => start.Missing.Any(d => branchOf[d] == b))],
                        // A subtask that does not compile on its own is checked only at integration.
                        ((!_options.VerifyOnlyAtEnd || job.Race is > 1) && s.VerifyAlone) ? job.BuildCommand : null,
                        timeoutSeconds,
                        job.Question,
                        repoMap,
                        Context: context,
                        WholeJob: plan.Subtasks.Count == 1,
                        ReproTest: job.ReproTest,
                        Memory: memory,
                        DependencyReports: DependencyReportsFor(s, byId, reports),
                        ProjectContext: projectContext,
                        WorkerRules: RulesOf(kind),
                        ContractFiles: contractFiles,
                        ContractOwner: contractOwner == s.Id,
                        Continues: carried.GetValueOrDefault(s.Id),
                        Swarm: stops.Replanner is { ShrinkOnly: false },
                        SwarmNotes: facts.For(s),
                        OthersFiles: s.FilesGuessed ? [.. byId.Values.Where(o => o.Id != s.Id).SelectMany(o => o.Files ?? []).Except(s.Files ?? []).Distinct()] : null,
                        Standards: StandardsOf(job),
                        Sessions: sessions);
                    // What the dependencies change is stale at a commit without them.
                    var staleFiles = start.Missing
                        .SelectMany(d => byId[d].Files ?? [])
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (await StartedAsync(s).ConfigureAwait(false) is not { } token) continue;
                    if (s.Assignee is { } memberId)
                    {
                        var session = await members.StartAsync(jobId, memberId, s.Worker, ct).ConfigureAwait(false);
                        var messages = await mailbox.TakePromptAsync(jobId, memberId, ct).ConfigureAwait(false);
                        var summary = members.Summary(jobId, memberId);
                        request = request with
                        {
                            MemberId = memberId, ResumeSession = string.IsNullOrWhiteSpace(session?.SessionId) ? null : session.SessionId,
                            KeepSession = true,
                            Context = string.Join("\n\n", new[] { request.Context, summary, messages }.Where(text => !string.IsNullOrWhiteSpace(text))),
                        };
                    }
                    var turn = new StartTurn(previous);
                    var memberStop = new CancellationTokenSource();
                    var memberStops = new JobStops { Shutdown = memberStop.Token, Replanner = stops.Replanner, Spread = stops.Spread };
                    allStops.Add(memberStops);
                    async Task<Attempt> RunManagedAsync()
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, memberStop.Token);
                        using var preserve = CancellationTokenSource.CreateLinkedTokenSource(shutdown, memberStop.Token);
                        memberStops.Shutdown = preserve.Token;
                        return await StartAsync(request, job, () => plan.Subtasks.Count, repoMap, staleFiles, memberStops, linked.Token, turn).ConfigureAwait(false);
                    }
                    var execution = RunManagedAsync();
                    running[execution] = id;
                    attemptTokens[execution] = token;
                    if (team is not null) teams.Track(team, id, token, memberStop, execution, new(s.Worker, request.Branch, "member reassigned", s.Files));
                    previous = turn.Given;
                }
            }

            if (stopped && !stops.Failing.IsCancellationRequested)
            {
                foreach (var stop in allStops)
                    await stop.Failing.CancelAsync().ConfigureAwait(false);
                await askingStop.CancelAsync().ConfigureAwait(false);
            }

            if (running.Count == 0 && asking.Count == 0 && landing.Count == 0)
            {
                if (team is not null && !cancelled && !stopped && board.Unfinished.Count > 0
                    && plan.Subtasks.Any(s => !board.Ended(s.Id) && (s.Assignee == "captain" || board.Describe()[s.Id] == "claimed")))
                {
                    await Task.WhenAny(team.Changed, cancelWake.Task).ConfigureAwait(false);
                    continue;
                }
                break;
            }

            var waitFor = running.Keys.Cast<Task>().Concat(asking.Keys).Concat(landing.Keys).ToList();
            if (team is not null) waitFor.Add(team.Changed);
            if (!cancelled)
                waitFor.Add(cancelWake.Task);
            if (maxParallel is not null)
                waitFor.AddRange(allStops.Select(s => s.Wake));
            var finished = await Task.WhenAny(waitFor).ConfigureAwait(false);
            if (finished is Task<AmendmentDraft> answer)
            {
                await AnsweredAsync(answer).ConfigureAwait(false);
                continue;
            }
            if (finished is Task<LaneMerge> merged)
            {
                await LandedAsync(merged).ConfigureAwait(false);
                continue;
            }
            if (finished is not Task<Attempt> done)
                continue; // woken by a cancellation, or by a subtask that began to wait and left its place

            var subtaskId = running[done];
            running.Remove(done);
            var attempt = await done.ConfigureAwait(false);
            if (attemptTokens.Remove(done, out var finishedToken))
            {
                if (team is not null) teams.Untrack(team, subtaskId, finishedToken);
                if (board.AttemptId(subtaskId) != finishedToken) continue;
                if (attempt.Outcome is { } finishedOutcome) outcomeTokens[finishedOutcome] = finishedToken;
            }
            if (byId[subtaskId].Assignee is { } finishedMember)
                await members.IdleAsync(jobId, finishedMember, byId[subtaskId].Worker, attempt.Outcome?.SessionId,
                    attempt.Outcome?.Report, CancellationToken.None).ConfigureAwait(false);
            if (!cancelled && !ct.IsCancellationRequested && job.Team?.QualityGates == true && QualityGateEngine.IsGate(byId[subtaskId]))
            {
                var report = QualityGateEngine.Parse(attempt.Outcome?.Report);
                var verdict = gates.Evaluate(plan, subtaskId, report, gateRound, ++gateAmendments);
                if (!verdict.Accepted)
                {
                    await FailAsync(subtaskId, new JobFailure(verdict.Error!, "quality_gate", verdict.Error, verdict.Error)).ConfigureAwait(false);
                    continue;
                }
                gateRound = verdict.ReviewRound;
                await store.AppendAsync(jobId, JobEventTypes.TaskVerdictRecorded,
                    new TaskVerdictRecorded(subtaskId, report!, gateRound), new EventScope(jobId, subtaskId), CancellationToken.None).ConfigureAwait(false);
                if (!verdict.Passed)
                {
                    board.Fail(subtaskId);
                    await store.AppendAsync(jobId, JobEventTypes.SubtaskFailed, new SubtaskFailed(subtaskId, report!.Summary),
                        new EventScope(jobId, subtaskId), CancellationToken.None).ConfigureAwait(false);
                    if (verdict.Escalated)
                    {
                        await store.AppendAsync(jobId, JobEventTypes.TeamEscalated,
                            new TeamEscalated(subtaskId, report!, gateRound), new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
                        await StopAsync(new JobFailure(report!.Summary, "quality_gate", report.Summary, report.Summary), _ => "quality gate escalated").ConfigureAwait(false);
                    }
                    else if (verdict.Amendment is { } amendment)
                    {
                        await store.AppendAsync(jobId, JobEventTypes.PlanAmended, amendment,
                            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
                        plan = PlanAmender.Apply(plan, amendment);
                        recorded = plan;
                        byId = plan.Subtasks.ToDictionary(task => task.Id);
                        topo = TopologicalOrder(plan);
                        levels = WaveVerifier.Levels(plan);
                        foreach (var added in amendment.Added) branchOf[added.Id] = BranchName(jobId, added.Id);
                        board.Amend(plan, PriorityOrder(plan));
                        if (team is not null) team.Plan = plan;
                    }
                    continue;
                }
            }
            if (await ReplanAsync(subtaskId, attempt).ConfigureAwait(false))
                continue;
            if (attempt.Outcome is { Succeeded: true } ended)
            {
                await LandAsync(subtaskId, ended).ConfigureAwait(false);
                continue;
            }

            // A cancelled job is reported as cancelled, not as a failure of whatever was running.
            if (cancelled || ct.IsCancellationRequested)
                continue;

            if (stopped)
            {
                board.Fail(subtaskId);
                continue;
            }
            await FailedAsync(subtaskId, attempt).ConfigureAwait(false);
            }
        }
        finally
        {
            if (onMemberWoken is not null)
                members.Woken -= onMemberWoken;
        }

        var amended = ReferenceEquals(recorded, swarm?.Recorded) ? null : recorded;
        var completed = board.Completed;
        var branches = completed.Select(id => branchOf[id]).ToList();
        if (cancelled || ct.IsCancellationRequested)
            return new ScheduleResult(false, true, completed, branches, null, Plan: amended);
        // Nothing runs and something never started: whatever the cause, the job did not do its plan.
        if (board.Unfinished is { Count: > 0 } forgotten)
        {
            var reason = $"subtasks never ran: [{string.Join(", ", forgotten)}]";
            await StopAsync(failure ?? new JobFailure(reason, null, reason, reason), _ => "never started").ConfigureAwait(false);
        }
        if (failure is null)
            return new ScheduleResult(true, false, completed, branches, null, Plan: amended, Integrated: lane?.Tip);
        return new ScheduleResult(false, false, completed, branches, failure.Reason, failure.Kind, failure.Cause, failure.Detail,
            // The scenes of a contract only make sense together.
            stopped || contractOwner is not null ? null : board.Missing, amended, lane?.Tip);
    }

    private sealed record JobFailure(string Reason, string? Kind, string? Cause, string? Detail);

    /// <summary>What reaches the subtasks of a job besides its cancel.</summary>
    private sealed class JobStops
    {
        /// <summary>Cancelled once a failure stopped the whole job: it ends the waits for quota, never a run.</summary>
        public CancellationTokenSource Failing { get; } = new();

        /// <summary>
        /// Cancelled, before the job, when the server stops. An early subtask gets it with the plan: without one, the resumed
        /// job plans again and nothing continues its work.
        /// </summary>
        public CancellationToken Shutdown { get; set; }

        /// <summary>Null when the plan cannot change.</summary>
        public Replanner? Replanner { get; set; }

        /// <summary>Null when each subtask runs on the worker of the plan.</summary>
        public FreeSpread? Spread { get; init; }

        private int _waiting;
        private volatile TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Subtasks started that wait for quota: they use no worker.</summary>
        public int Waiting => Volatile.Read(ref _waiting);

        /// <summary>Ends when a subtask begins to wait.</summary>
        public Task Wake => _wake.Task;

        /// <summary>Called before <see cref="Waiting"/> is read, so a wait that begins later is not missed.</summary>
        public void ResetWake()
        {
            if (_wake.Task.IsCompleted)
                _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void WaitBegins()
        {
            Interlocked.Increment(ref _waiting);
            _wake.TrySetResult();
        }

        public void WaitEnds() => Interlocked.Decrement(ref _waiting);
    }

    /// <param name="UnderlyingReason">Why it failed, as the failure is classified.</param>
    /// <param name="Detail">The same in full, when the repair or the review have more to say.</param>
    internal sealed record Attempt(
        SubtaskOutcome? Outcome, string? Error, string? Kind = null, string? UnderlyingReason = null, string? Detail = null);

    /// <summary>
    /// Starts a root subtask of a plan the lead is still writing (see <see cref="LeadOptions.StreamPlan"/>). The run is
    /// handed to <see cref="RunAsync"/> through its <c>early</c> argument when the final plan keeps it, or stopped with
    /// <see cref="EarlySubtask.StopAsync"/> when it does not. Its branch is the one the scheduler would give it.
    /// </summary>
    /// <param name="subtask">The subtask to run, already with the text of the issues it cites.</param>
    /// <param name="streamed">The subtask as the stream gave it, compared with the final plan.</param>
    /// <param name="subtaskCount">Subtasks known so far; the final plan updates it.</param>
    public async Task<EarlySubtask> StartEarly(
        string jobId, Subtask subtask, Subtask streamed, JobCreated job, int timeoutSeconds, int attempt, long elapsedMs,
        int subtaskCount, CancellationToken ct, string? context = null, string? memory = null,
        string? sessions = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var handle = new EarlySubtask(streamed, attempt, elapsedMs, cts, subtaskCount);
        var projectContext = await ProjectContextAsync(job, ct).ConfigureAwait(false);
        // There is no plan yet to name a contract owner; a kind with a contract does not stream its plan.
        var kind = kinds.Resolve(JobKinds.Normalize(job.Kind), null);
        var request = new SubtaskRunRequest(
            jobId, subtask, job.RepoPath, job.Prompt, job.BaseRef, job.BaseCommit,
            BranchName(jobId, subtask.Id),
            [],
            ((!_options.VerifyOnlyAtEnd || job.Race is > 1) && subtask.VerifyAlone) ? job.BuildCommand : null,
            timeoutSeconds,
            job.Question,
            null,
            Context: context,
            WholeJob: false,
            ReproTest: job.ReproTest,
            Memory: memory,
            ProjectContext: projectContext,
            WorkerRules: RulesOf(kind),
            ContractFiles: kind.ContractOf(1),
            Standards: StandardsOf(job),
            Sessions: sessions);
        // Only roots start early: nothing they read is stale.
        var stops = new JobStops();
        _earlyStops.Add(handle, stops);
        handle.Run = StartAsync(request, job, () => handle.SubtaskCount, null, new HashSet<string>(), stops, cts.Token);
        return handle;
    }

    /// <summary>What the workspace of the job tells every subtask, with the files a change finds in its worktree.</summary>
    private async Task<string?> ProjectContextAsync(JobCreated job, CancellationToken ct)
    {
        if (job.WorkspaceId is null || _workspaces is null)
            return null;
        IReadOnlyList<WorkspaceAttachment> attachments = job.Question ? []
            : await WorkspaceAttachments.ListAsync(_workspaces, _paths!, job.WorkspaceId, ct, job.Kind, job.RepoPath, job.BaseCommit, logger).ConfigureAwait(false);
        var text = (await WorkspaceContextBuilder.BuildWithReportAsync(
            (await _workspaces.GetAsync(job.WorkspaceId, ct).ConfigureAwait(false))!, job.RepoPath,
            _options.Workspaces.ContextMaxChars, _options.Workspaces.MaxContextFileChars,
            WorkspaceAttachments.FilesRoot(_paths!, job.WorkspaceId), ct, job.Prompt,
            WorkspaceAttachments.TextPaths(attachments)).ConfigureAwait(false)).Text;
        var note = WorkspaceAttachments.WorktreeNote(attachments);
        return note is null ? text : string.IsNullOrWhiteSpace(text) ? note : $"{text.TrimEnd()}\n\n{note}";
    }

    /// <summary>
    /// The catalog of the repository and the skills the request matches, read from the base checkout and never from a
    /// worktree; null for a question, when the option is off or the repository has nothing to tell.
    /// </summary>
    private string? StandardsOf(JobCreated job)
    {
        var o = _options.RepoStandards;
        if (job.Question || RepoStandardsLoader.Load(job.RepoPath, o) is not { } standards)
            return null;
        var catalog = RepoStandardsLoader.Catalog(standards);
        var matching = RepoStandardsLoader.Matching(job.RepoPath, standards, job.Prompt, o);
        return matching is null ? catalog : $"{catalog}\n\n{matching}";
    }

    /// <summary>The rules of the kind plus what its workers may run.</summary>
    private string? RulesOf(KindDefinition kind) => JobMcp.PolicyOf(_options.Kinds.For(kind.Name)) is { } commands
        ? string.IsNullOrWhiteSpace(kind.WorkerRules) ? commands.PromptRule : $"{kind.WorkerRules.TrimEnd()}\n{commands.PromptRule}"
        : kind.WorkerRules;

    public const string NeedsHuman = "needs_human";
    public const string BudgetExceeded = "budget_exceeded";

    /// <summary>The privacy level of the repository allows nobody who could do the work.</summary>
    public const string PrivacyRefused = "privacy";

    /// <summary>The kind of failure when the policy does not let a call happen.</summary>
    internal static string StopKind(string? reason) => Privacy.DataScope.IsRefusal(reason) ? PrivacyRefused : BudgetExceeded;

    /// <summary>Failure kind of a job stopped because the merged result of a wave failed its check (see <see cref="CapatazOptions.VerifyEachWave"/>).</summary>
    public const string WaveVerifyFailed = "wave_verify_failed";

    private const int WaveFailureTailLines = 20;

    /// <summary>
    /// Runs the check of one wave and writes wave.verified; returns the failure reason, or null when the wave passed, was
    /// skipped (a merge conflict or an error, left to the integration) or the job was cancelled.
    /// </summary>
    private async Task<string?> CheckWaveAsync(
        string jobId, JobCreated job, int wave, IReadOnlyList<string> branches, IReadOnlyList<string> subtaskIds, string command,
        CancellationToken ct)
    {
        WaveVerified verified;
        try
        {
            var check = await _waveVerifier!.VerifyAsync(jobId, job.RepoPath, job.BaseCommit, wave, branches, command, ct).ConfigureAwait(false);
            if (check.Result is { Cancelled: true } || ct.IsCancellationRequested)
                return null;
            verified = check.Result is { } r
                ? new WaveVerified(wave + 1, subtaskIds, command, check.Commit, r.Passed, r.ExitCode, r.TimedOut, r.OutputTail)
                : new WaveVerified(wave + 1, subtaskIds, command, check.Commit, true, 0, false, [], check.Skipped);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            verified = new WaveVerified(wave + 1, subtaskIds, command, null, true, 0, false, [], $"the check could not run: {ex.Message}");
        }

        await store.AppendAsync(jobId, JobEventTypes.WaveVerified, verified, new EventScope(jobId, null), CancellationToken.None)
            .ConfigureAwait(false);
        if (verified.Passed)
            return null;
        var what = verified.TimedOut ? "timed out" : $"failed with exit code {verified.ExitCode}";
        var tail = string.Join('\n', verified.OutputTail.TakeLast(WaveFailureTailLines));
        return $"wave {wave + 1} check ({string.Join(", ", subtaskIds)}) {what}: {command}" + (tail.Length > 0 ? $"\n{tail}" : "");
    }
    private const string BuildFailedPrefix = "build failed:";
    private const string NoChangesMarker = "without changing any file";

    /// <summary>
    /// A rejected build, a worker that changed nothing, one stopped by its step limit or one whose session ended on a denied
    /// permission is worth repairing;
    /// timeouts, unknown workers and cancellation are not.
    /// </summary>
    private static bool IsRepairable(SubtaskOutcome outcome)
    {
        if (outcome.Reason is not { } reason)
            return false;
        if (!reason.StartsWith(BuildFailedPrefix, StringComparison.Ordinal)
            && FailureClassifier.Classify(reason).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited or FailureClass.ProviderAuthOrBilling)
            return false;
        return reason.StartsWith(BuildFailedPrefix, StringComparison.Ordinal)
            || reason.StartsWith(WorkerFailures.MaxSteps, StringComparison.Ordinal)
            || reason.StartsWith(WorkerFailures.Stuck, StringComparison.Ordinal)
            || reason.StartsWith(WorkerFailures.Denied, StringComparison.Ordinal)
            || reason.Contains(NoChangesMarker, StringComparison.Ordinal);
    }

    /// <summary>A rejected build is the user's code, whatever its output says.</summary>
    private static bool IsOutOfCredit(SubtaskOutcome outcome) =>
        outcome.Reason is { } reason
        && !reason.StartsWith(BuildFailedPrefix, StringComparison.Ordinal)
        && WorkerFailures.SaysOutOfCredit(reason);

    /// <summary>How the failure of a subtask starts when no worker got its quota back in time; the provider's error follows.</summary>
    public const string NoWorkerWithQuota = "no worker with quota left: ";

    /// <summary>The policy stopped for a spent quota (<c>ModelPolicy.QuotaStopReason</c>), not for the budget.</summary>
    private static bool IsQuotaStop(string? reason) =>
        reason is not null
        && reason.StartsWith("a cota de ", StringComparison.Ordinal)
        && reason.Contains(" esgotou ", StringComparison.Ordinal);

    private static bool ShouldFailover(SubtaskOutcome outcome, JobCreated job)
    {
        // A rejected build is the user's code, whatever its output says: it goes to repair, not to another worker.
        if (outcome.Reason is not { } reason || reason.StartsWith(BuildFailedPrefix, StringComparison.Ordinal))
            return false;
        var timedOut = reason.Contains("timed out", StringComparison.OrdinalIgnoreCase);
        var failure = FailureClassifier.Classify(reason, timedOut).Class;
        // The provider refused the call: a repair on the same worker would be refused again.
        if (failure is FailureClass.ProviderAuthOrBilling or FailureClass.RateLimited or FailureClass.QuotaExhausted or FailureClass.ContextOverflow)
            return true;
        if (!job.Question && IsRepairable(outcome))
            return false;
        if (failure is FailureClass.TransientInfra)
            return true;
        // A question is never repaired, so another worker is the only way out of these.
        return job.Question
            && (failure is FailureClass.PermissionDenied
                || reason.StartsWith(WorkerFailures.Stuck, StringComparison.Ordinal)
                || reason.StartsWith("Worker exited with code ", StringComparison.Ordinal)
                || reason.StartsWith("Worker finished without an answer", StringComparison.Ordinal));
    }

    /// <summary>The pause after the first rate limit that does not say when it ends; it doubles at each one in a row.</summary>
    private static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(1);

    /// <param name="refusals">Rate limits in a row of each worker of the subtask.</param>
    /// <returns>How long the worker is left alone after <paramref name="reason"/>; zero when its provider says when it is back.</returns>
    private TimeSpan PauseAfter(Dictionary<string, int> refusals, string worker, string reason)
    {
        if (FailureClassifier.Classify(reason) is not { Class: FailureClass.RateLimited, RetryAfter: null })
        {
            refusals.Remove(worker);
            return TimeSpan.Zero;
        }
        var before = refusals.GetValueOrDefault(worker);
        refusals[worker] = before + 1;
        var ceiling = TimeSpan.FromSeconds(Math.Max(1, _options.Admission.PollSeconds));
        var pause = FirstPause * Math.Pow(2, Math.Min(before, 20));
        return pause < ceiling ? pause : ceiling;
    }

    /// <param name="request">Its <see cref="SubtaskRunRequest.Continues"/> is set when the job was resumed with partial work on the branch.</param>
    /// <param name="turn">Null when nothing else starts with it.</param>
    private async Task<Attempt> StartAsync(
        SubtaskRunRequest request, JobCreated job, Func<int> subtaskCount, string? repoMap, IReadOnlySet<string> staleFiles,
        JobStops stops, CancellationToken ct, StartTurn? turn = null)
    {
        // Commit, on the branch of the subtask, of the work of a worker its provider stopped, until another one finishes it.
        string? partial = null;
        // A worker failed and left its branch, with or without a commit: until another one or the repair finishes the work, a cancel
        // of the user deletes it. A shutdown keeps it.
        using var callContext = FreeCallScope.EnterTask(request.JobId, request.Subtask.Id);
        var leftBranch = request.Continues is not null;
        // When the subtask first waited for quota: the ceiling counts from here, over every wait of the subtask.
        DateTimeOffset? waitingSince = null;
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refusals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        ResourceHold? held = null;
        // Over every job of the repository: a shared database or device does not know which job uses it.
        var named = job.Question ? [] : ExclusiveResources.Used(request.Subtask.Files, ExclusiveResources.Of(request.RepoPath));
        // More than a run and its queue take: only one that hangs loses the resources.
        var lasts = TimeSpan.FromSeconds(Math.Max(60, request.TimeoutSeconds) * 2) + TimeSpan.FromMinutes(10);

        void Release()
        {
            if (held is not null)
                resources.Release(held);
            held = null;
        }

        // False when the job failed while the subtask waited.
        async Task<bool> HoldAsync()
        {
            if (named.Count == 0 || (held is not null && resources.Renew(held, lasts)))
                return true;
            held = resources.TryTake(request.RepoPath, named, lasts);
            if (held is not null)
                return true;
            await store.AppendAsync(request.JobId, JobEventTypes.SwarmNotice, new SwarmNotice(SwarmNotices.ResourceBusy, request.Subtask.Id, named),
                new EventScope(request.JobId, null), CancellationToken.None).ConfigureAwait(false);
            turn?.Release();
            stops.WaitBegins();
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, stops.Failing.Token);
                held = await resources.TakeAsync(request.RepoPath, named, lasts, wait.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                stops.WaitEnds();
            }
        }

        async Task<QuotaWait> WaitAsync(string error, string? failure, TimeSpan pause = default)
        {
            waitingSince ??= time.GetUtcNow();
            // Who waits for quota, maybe for hours, keeps nobody else waiting.
            Release();
            turn?.Release();
            stops.WaitBegins();
            try
            {
                return await WaitForQuotaAsync(request, job, tried, error, failure, pause, waitingSince.Value, stops.Failing.Token, ct).ConfigureAwait(false);
            }
            finally
            {
                stops.WaitEnds();
            }
        }

        try
        {
            if (request.Continues is not null)
            {
                // The resume left the branch at the partial commit.
                partial = worktrees is null
                    ? null
                    : await worktrees.BranchTipAsync(request.RepoPath, request.Branch, ct).ConfigureAwait(false);
                if (partial is null)
                    request = request with { Continues = null };
            }

            // Contestants of a race each run once, on the worker they were given: no swap, no failover, no repair, no wait.
            var race = job.Race is > 1;
            // The wait already took the probe of the worker it gave back.
            var acquired = false;
            var choice = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id, 1, 0, request.Subtask.Worker, request.Subtask.Model, request.Subtask.Effort,
                    job.AllowedWorkers, job.ForceClaude, RouteReasons.Plan, Complexity: job.Decision?.Complexity),
                ct).ConfigureAwait(false);
            if (!choice.Proceed)
            {
                var reason = choice.StopReason ?? BudgetExceeded;
                if (race || !IsQuotaStop(reason))
                    return await NotRunAsync(request, reason, StopKind(reason)).ConfigureAwait(false);
                var (back, error, _) = await WaitAsync(reason, null).ConfigureAwait(false);
                if (back is null)
                    return await NotRunAsync(request, NoWorkerWithQuota + error, BudgetExceeded).ConfigureAwait(false);
                choice = back;
                acquired = true;
            }
            else if (!race && stops.Spread is { } spread)
            {
                choice = await SpreadAsync(spread, request, job, choice, ct).ConfigureAwait(false);
            }
            request = WithRoute(request, choice);

            var tokens = PromptTokens(request, job);

            // The size is tested first: IsCircuitOpen reserves the probe of a half-open circuit.
            var tooSmall = !race && job.Decision?.AutoWorkers == true && WorkerTooSmall(request.Subtask.Worker, tokens);
            var current = tooSmall ? catalog!.Get(request.Subtask.Worker).MaxContextTokens : null;
            if (!race && (tooSmall || (!acquired && IsCircuitOpen(request.Subtask.Worker, request.Model))))
            {
                if (await TryPickFallbackAsync(request, job, tried, current, tokens, ct).ConfigureAwait(false) is { } preSwap)
                {
                    tried.Add(request.Subtask.Worker);
                    request = WithRoute(request, preSwap);
                }
                else if (!tooSmall && QuotaOutOf(request.Subtask.Worker, request.Model) is { } spent)
                {
                    // The provider would refuse the run: the subtask waits instead of spending an attempt on it.
                    var (back, error, _) = await WaitAsync(spent.Reason, null).ConfigureAwait(false);
                    if (back is null)
                        return await NotRunAsync(request, NoWorkerWithQuota + error, null).ConfigureAwait(false);
                    request = WithRoute(request, back);
                }
            }

            // The handoff is made once: the failover and the repair reuse the one in the request.
            if (!race && !job.Question && job.Scout && _scout is not null && request.Handoff is null)
            {
                turn?.Release();
                var handoff = await RunScoutAsync(request, job, repoMap, ct).ConfigureAwait(false);
                if (handoff is not null)
                    request = request with { Handoff = handoff };
            }

            // Only the run gets the packet: a repair works on a changed branch, where the copied contents are stale.
            var packet = await BuildContextPacketAsync(request, staleFiles, repoMap, ct).ConfigureAwait(false);

            SubtaskOutcome outcome;
            var retriedSilent = false;
            // The free routes this subtask already used up: the pause, if it comes to that, is until the first one back.
            var spentRoutes = new FreeLimits();

            async Task HandOverAsync(PolicyChoice next)
            {
                if (outcome.PartialCommit is not null)
                {
                    // The next worker starts from this commit, on the same branch.
                    request = request with
                    {
                        Continues = new PriorAttempt(request.Subtask.Worker, request.Branch, outcome.Reason ?? "", outcome.ChangedFiles ?? []),
                    };
                    packet = await BuildContextPacketAsync(request, staleFiles, repoMap, ct).ConfigureAwait(false);
                }
                else if (worktrees is not null && partial is not null)
                {
                    // This attempt added nothing: the next one continues from the same commit as it did.
                    await worktrees.MoveBranchAsync(request.RepoPath, request.Branch, partial, ct).ConfigureAwait(false);
                }
                else if (worktrees is not null)
                {
                    // The failed attempt left its branch behind (only its worktree is removed): the next worker starts
                    // from the base again, and `git worktree add -b` refuses a branch that already exists.
                    await worktrees.DeleteBranchAsync(request.RepoPath, request.Branch, ct).ConfigureAwait(false);
                }

                request = WithRoute(request, next);
                stops.Spread?.Take(request.Subtask.Id, [(next.Route.Worker, AllowanceOf(next.Route.Worker))]);
            }

            while (true)
            {
                if (!await HoldAsync().ConfigureAwait(false))
                    return await NotRunAsync(request, "job failed", null).ConfigureAwait(false);
                (outcome, var retry, var refused) = await RunAttemptAsync(WithContextPacket(request, job, packet), race, ct, turn).ConfigureAwait(false);
                // A run the shutdown interrupted may have finished its work: its branch stays for the resumed job to look at.
                leftBranch = !outcome.Succeeded && outcome.Reason?.StartsWith(JobRunner.ShutdownReason, StringComparison.Ordinal) != true;
                partial = outcome.PartialCommit ?? partial;
                // The run stopped at the free calls of the job. Work it delivered that did not pass goes to the repair instead.
                if (refused is not null && retry is null && !ct.IsCancellationRequested && !outcome.Succeeded
                    && (outcome.Commit is null || outcome.PartialCommit is not null))
                {
                    spentRoutes.Add(refused);
                    tried.Add(request.Subtask.Worker);
                    if (outcome.PartialCommit is not null)
                        FreeCallScope.Current?.ForgetDiff();
                    var next = await _policy.ChooseAsync(new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id,
                        1, 0, request.Subtask.Worker, request.Model, request.Effort, job.AllowedWorkers,
                        job.ForceClaude, RouteReasons.Plan, ExcludedWorkers: [.. tried], Complexity: job.Decision?.Complexity)
                        { OutOfCalls = spentRoutes.Nearest }, ct).ConfigureAwait(false);
                    if (next.Proceed && catalog?.Get(next.Route.Worker).Billing == WorkerBilling.Free
                        && !tried.Contains(next.Route.Worker))
                    {
                        await HandOverAsync(next).ConfigureAwait(false);
                        continue;
                    }
                    FreeCallScope.Current?.Stop(spentRoutes.Nearest!);
                    ct.ThrowIfCancellationRequested();
                    break;
                }
                // A run that ended well before the request reached it keeps its result.
                if (retry is not null && !outcome.Succeeded && !ct.IsCancellationRequested)
                {
                    var again = await ChooseRetryAsync(request, job, retry, tried, tokens, ct).ConfigureAwait(false);
                    if (retry.FromScratch)
                    {
                        partial = null;
                        outcome = outcome with { PartialCommit = null };
                        if (request.Continues is not null)
                        {
                            request = request with { Continues = null };
                            packet = await BuildContextPacketAsync(request, staleFiles, repoMap, ct).ConfigureAwait(false);
                        }
                    }
                    await HandOverAsync(again).ConfigureAwait(false);
                    continue;
                }
                if (outcome.Succeeded || race || ct.IsCancellationRequested || !ShouldFailover(outcome, job))
                    break;
                // Without another swap left, a worker out of quota is still worth waiting for.
                var outOfQuota = FailureClassifier.ComesBack(outcome.Reason);

                // After a context overflow only a worker with a larger window is worth trying.
                var largerThan = FailureClassifier.Classify(outcome.Reason).Class == FailureClass.ContextOverflow
                    ? catalog?.Get(request.Subtask.Worker).MaxContextTokens
                    : null;
                tried.Add(request.Subtask.Worker);
                // Providers are added to `tried` before another is selected, so this pool is finite. A fixed failover
                // cap made a quota error stop at the third provider even when another configured provider could run.
                var fallback = await TryPickFallbackAsync(request, job, tried, largerThan, tokens, ct, outcome.Reason).ConfigureAwait(false);
                if (fallback is null && !retriedSilent && StuckDetector.IsSilence(outcome.Reason)
                    && !IsCircuitOpen(request.Subtask.Worker, request.Model))
                {
                    retriedSilent = true;
                    fallback = new PolicyChoice(true, request.Route!);
                }
                if (fallback is null && !outOfQuota)
                    break;
                if (fallback is null)
                {
                    var pause = PauseAfter(refusals, request.Subtask.Worker, outcome.Reason!);
                    var (back, error, told) = await WaitAsync(outcome.Reason!, outcome.Reason, pause).ConfigureAwait(false);
                    if (back is null)
                    {
                        var reason = NoWorkerWithQuota + error;
                        // The wait put the subtask back among the pending ones: this ends it.
                        if (told)
                            await SkippedAsync(request, reason).ConfigureAwait(false);
                        return new Attempt(outcome with { Reason = reason }, null, null, error, reason);
                    }
                    fallback = back;
                }

                await HandOverAsync(fallback).ConfigureAwait(false);
            }

            // No other worker took over an empty account: a repair would only reach Claude for a subtask that never ran.
            if (!outcome.Succeeded && !ct.IsCancellationRequested && IsOutOfCredit(outcome))
                return new Attempt(outcome, null, WorkerFailures.OutOfCredit, outcome.Reason);
            // It changed nothing because it needs a file it may not edit: a repair would find the same, and the plan can give it.
            var asksForFile = stops.Replanner is { ShrinkOnly: false, HasRoom: true } && outcome is { Succeeded: false, Handoff.Needs.Count: > 0 }
                && outcome.Reason?.Contains(NoChangesMarker, StringComparison.Ordinal) == true;
            var (final, repairNote) = outcome.Succeeded || race || job.Question || asksForFile || !IsRepairable(outcome) || ct.IsCancellationRequested
                || !await HoldAsync().ConfigureAwait(false)
                ? (outcome, null)
                : await RepairAsync(request, job, outcome, ct).ConfigureAwait(false);
            // From here on the branch is what the subtask ended with, for the integration or for whoever looks at the failure.
            if (final.Succeeded || !ct.IsCancellationRequested)
                leftBranch = false;
            string? underlyingReason = !outcome.Succeeded ? outcome.Reason : null;
            string? reviewDetail = null;
            if (final.Succeeded && !race && !job.Question && !ct.IsCancellationRequested)
            {
                var (reviewed, reviewCause, found) = await WaveReviewAsync(
                    request with { Continues = null }, job, final, subtaskCount(), ct).ConfigureAwait(false);
                final = reviewed;
                if (!final.Succeeded)
                {
                    underlyingReason = reviewCause;
                    reviewDetail = found;
                }
            }
            // Before the success is reported: the dependents merge the branch of the contract when they start.
            string? preparationKind = null;
            if (final.Succeeded && request.ContractOwner && !job.Question && !ct.IsCancellationRequested)
            {
                var preparation = await contract.RunAsync(request.JobId, job, request.Branch, ct).ConfigureAwait(false);
                if (preparation.Failure is { } failure)
                {
                    final = final with { Succeeded = false, Reason = failure };
                    underlyingReason = failure;
                    preparationKind = preparation.FailureKind;
                }
                else if (preparation.Commit is { } commit)
                {
                    final = final with { Commit = commit, NoChanges = false };
                }
            }
            // A subtask that even the repair could not fix needs a human: the job says so, so that it can be resumed.
            return new Attempt(
                final,
                null,
                preparationKind
                    ?? (!final.Succeeded && final.Reason is NeedsHuman or WorkerFailures.ClaudeLoginExpired ? NeedsHuman : null),
                final.Reason == WorkerFailures.ClaudeLoginExpired ? final.Reason : underlyingReason ?? final.Reason,
                final.Succeeded ? null : WithNote(reviewDetail ?? underlyingReason ?? final.Reason, repairNote));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new Attempt(null, "cancelled");
        }
        catch (Exception ex)
        {
            return new Attempt(null, ex.Message);
        }
        finally
        {
            Release();
            turn?.Give();
            stops.Spread?.Give(request.Subtask.Id);
            if (leftBranch && ct.IsCancellationRequested)
            {
                // A pause for quota is not a cancel of the person: the work done until then waits on the branch.
                if (!stops.Shutdown.IsCancellationRequested && (partial is null || FreeCallScope.Current?.PauseReason is null))
                    await DropBranchAsync(request.RepoPath, request.Branch, request.Subtask.Id).ConfigureAwait(false);
                else if (partial is not null)
                    await KeepPartialAsync(request, partial).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// One attempt, which a person may stop to have the subtask run again: the request comes with the outcome. A contestant
    /// of a race cannot be stopped that way.
    /// </summary>
    private async Task<(SubtaskOutcome Outcome, SubtaskRetry? Retry, FreeLimit? Refused)> RunAttemptAsync(
        SubtaskRunRequest request, bool race, CancellationToken ct, StartTurn? turn)
    {
        if (race)
            return (await RunReservedAsync(request, ct, turn).ConfigureAwait(false), null, null);

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Stop()
        {
            try { attempt.Cancel(); } catch (ObjectDisposedException) { }
        }
        SubtaskOutcome outcome;
        using var watch = FreeCallScope.Current?.WatchRoutes();
        using (retries.Track(request.JobId, request.Subtask.Id, Stop))
        {
            try
            {
                outcome = await RunReservedAsync(request, attempt.Token, turn).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Stopped before it was queued.
                outcome = new SubtaskOutcome(request.Subtask.Id, "", false, SubtaskRetryRegistry.Reason, null);
            }
        }
        return (outcome, retries.Take(request.JobId, request.Subtask.Id), watch?.Refusal);
    }

    /// <summary>
    /// Who runs a subtask a person asked to run again: the worker asked, else the next one of the policy. The worker it had
    /// goes on when that one may not run or there is nobody else: the request never fails the job.
    /// </summary>
    private async Task<PolicyChoice> ChooseRetryAsync(
        SubtaskRunRequest request, JobCreated job, SubtaskRetry retry, HashSet<string> tried, int tokens, CancellationToken ct)
    {
        // A model belongs to a worker: asked alone, it is for the one the subtask has.
        var worker = retry.Worker ?? (retry.Model is null ? null : request.Subtask.Worker);
        var same = string.Equals(worker, request.Subtask.Worker, StringComparison.OrdinalIgnoreCase);
        var choice = worker is null
            ? await TryPickFallbackAsync(request, job, tried, null, tokens, ct).ConfigureAwait(false)
            : await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id, tried.Count + 1, 0,
                    worker, retry.Model ?? (same ? request.Model : null), retry.Effort ?? (same ? request.Effort : null), [worker],
                    job.ForceClaude, RouteReasons.Request, Complexity: job.Decision?.Complexity),
                ct).ConfigureAwait(false);
        if (choice is not { Proceed: true })
        {
            if (worker is not null)
                logger?.LogWarning("Subtask {SubtaskId} of job {JobId} runs again on {Current}: {Worker} may not run ({Reason})",
                    request.Subtask.Id, request.JobId, request.Subtask.Worker, worker, choice?.StopReason);
            return new PolicyChoice(true, request.Route!);
        }

        // What was asked for goes over what the policy prefers for that worker, but not to another one it put in its place.
        var route = choice.Route;
        if (worker is null)
            return choice with { Route = route with { Effort = retry.Effort ?? route.Effort } };
        return string.Equals(route.Worker, worker, StringComparison.OrdinalIgnoreCase)
            ? choice with
            {
                Route = route with
                {
                    Model = retry.Model ?? (same ? request.Model : route.Model),
                    Effort = retry.Effort ?? (same ? request.Effort : route.Effort),
                },
            }
            : choice;
    }

    /// <summary>
    /// Shares the subtasks of a split job between the free workers it may use, one allowance each. A model somebody named
    /// stays, and so do the workers of a comparison and a worker that is not free.
    /// </summary>
    private async Task<PolicyChoice> SpreadAsync(
        FreeSpread spread, SubtaskRunRequest request, JobCreated job, PolicyChoice choice, CancellationToken ct)
    {
        var planned = choice.Route.Worker;
        if (_selector is null || catalog is null || KeepsItsWorkers(job) || job.Decision is { ModelPinned: true }
            || catalog.Get(planned).Billing != WorkerBilling.Free)
            return choice;
        try
        {
            var free = Candidates(job, null, widen: false).Where(w => catalog.Get(w).Billing == WorkerBilling.Free).ToList();
            // The selector leaves out who has no quota left, an open circuit or too small a window.
            var able = await _selector.SelectAsync(
                new RouteSelectionRequest(RouteAction.Subtask, request.RepoPath, free, job.ForceClaude, PromptTokens(request, job),
                    PlanSkipSignals: _options.Lead.PlanSkipSignals, Complexity: job.Decision?.Complexity), ct).ConfigureAwait(false);
            var workers = able.Ranked.Select(r => r.Candidate.Provider).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(w => string.Equals(w, planned, StringComparison.OrdinalIgnoreCase) ? 0 : 1).DefaultIfEmpty(planned);
            var worker = spread.Take(request.Subtask.Id, [.. workers.Select(w => (w, AllowanceOf(w)))]);
            if (string.Equals(worker, planned, StringComparison.OrdinalIgnoreCase))
                return choice;
            var other = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id, 1, 0, worker, null, null, [worker],
                    job.ForceClaude, RouteReasons.Spread, Complexity: job.Decision?.Complexity), ct).ConfigureAwait(false);
            if (other.Proceed)
                return other with { Route = other.Route with { Reason = RouteReasons.Spread } };
            spread.Take(request.Subtask.Id, [(planned, AllowanceOf(planned))]);
            return choice;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Subtask {SubtaskId} of job {JobId} stays on {Worker}", request.Subtask.Id, request.JobId, planned);
            return choice;
        }
    }

    /// <summary>Workers of one allowance count as one: sharing the work between them gains no quota.</summary>
    private string AllowanceOf(string worker) => catalog?.Get(worker).QuotaSource ?? worker;

    private static SubtaskRunRequest WithRoute(SubtaskRunRequest request, PolicyChoice choice) => request with
    {
        Subtask = string.Equals(request.Subtask.Worker, choice.Route.Worker, StringComparison.OrdinalIgnoreCase)
            ? request.Subtask
            : request.Subtask with { Worker = choice.Route.Worker, Model = null, Effort = null },
        Model = choice.Route.Model,
        Effort = choice.Route.Effort,
        Route = choice.Route,
    };

    private int PromptTokens(SubtaskRunRequest request, JobCreated job) =>
        Math.Max(job.PromptTokens ?? 0, TokenEstimator.Estimate(SubtaskPrompt.Build(request), _context.CharsPerToken));

    /// <summary>The end of a subtask that no worker ran.</summary>
    private async Task<Attempt> NotRunAsync(SubtaskRunRequest request, string reason, string? kind)
    {
        await SkippedAsync(request, reason).ConfigureAwait(false);
        return new Attempt(new SubtaskOutcome(request.Subtask.Id, "", false, reason, null), null, kind);
    }

    private Task SkippedAsync(SubtaskRunRequest request, string reason) =>
        store.AppendAsync(request.JobId, JobEventTypes.SubtaskSkipped, new SubtaskSkipped(request.Subtask.Id, reason),
            new EventScope(request.JobId, null), CancellationToken.None);

    /// <param name="Choice">Null when nobody came back.</param>
    /// <param name="Error">The error of the provider that made the subtask wait.</param>
    /// <param name="Told">subtask.waiting was written.</param>
    private sealed record QuotaWait(PolicyChoice? Choice, string Error, bool Told);

    /// <summary>A worker whose circuit a spent quota or a rate limit keeps open until <paramref name="Until"/>.</summary>
    private sealed record QuotaOut(string Worker, string? Model, string Reason, DateTimeOffset Until);

    /// <summary>Null when the worker is not out for its quota, or when nothing tells when it comes back.</summary>
    private QuotaOut? QuotaOutOf(string worker, string? model)
    {
        if (health is null || health.IsAvailable(worker, model))
            return null;
        var status = health.GetStatus(worker, model);
        return status is { CircuitOpenUntil: { } until, LastFailureReason: { } reason } && FailureClassifier.ComesBack(reason)
            ? new QuotaOut(worker, model, reason, until)
            : null;
    }

    /// <summary>
    /// The workers that may run the subtask once their quota comes back, the first one back first: its own and the ones a
    /// failover would look at, but none on the account of its own, which comes back at the same time.
    /// </summary>
    private async Task<List<QuotaOut>> OutOfQuotaAsync(
        SubtaskRunRequest request, JobCreated job, string? failure, CancellationToken ct)
    {
        var current = request.Subtask.Worker;
        var tokens = PromptTokens(request, job);
        string? AccountOf(string worker) => catalog is null ? null : QuotaAccount.Key(catalog.Get(worker), worker);
        var account = AccountOf(current);
        var found = Candidates(job, failure, widen: false).Concat(Candidates(job, failure, widen: true))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(w => !string.Equals(AccountOf(w), account, StringComparison.OrdinalIgnoreCase) && !WorkerTooSmall(w, tokens))
            .Select(w => QuotaOutOf(w, null))
            .OfType<QuotaOut>()
            .ToList();
        if (found.Count > 0)
        {
            try
            {
                // Their circuits are open, so the question reserves no probe.
                var (_, excluded) = await catalog.EligibleAsync([.. found.Select(o => o.Worker)], job.ForceClaude, ct).ConfigureAwait(false);
                found.RemoveAll(o => excluded.Any(x =>
                    WorkerExclusions.CannotRun(x.Reason) && string.Equals(x.Name, o.Worker, StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                found.Clear();
            }
        }
        if (QuotaOutOf(current, request.Model) is { } own)
            found.Add(own);
        // A short block may be over before its failed run is wrapped up.
        else if (failure is not null && health?.GetStatus(current, request.Model) is { CircuitOpenUntil: null, LastFailureReason: { } last }
            && FailureClassifier.ComesBack(last))
            found.Add(new QuotaOut(current, request.Model, last, time.GetUtcNow()));
        return [.. found.OrderBy(o => o.Until)];
    }

    /// <summary>
    /// Holds the subtask until the circuit of a worker out of quota closes; that worker, with its probe taken, leaves
    /// <paramref name="tried"/>. No choice when the wait reached <see cref="AdmissionOptions.MaxWaitHours"/> (0 = no
    /// ceiling), nothing tells when a quota comes back or the job is failing.
    /// </summary>
    /// <param name="error">Why the subtask waits, used when no worker said it better.</param>
    /// <param name="failure">The provider failure of the run before; null when the subtask did not run yet.</param>
    /// <param name="pause">How long the subtask's own worker is left alone, even when its circuit closes before.</param>
    /// <param name="since">When the subtask first waited.</param>
    private async Task<QuotaWait> WaitForQuotaAsync(
        SubtaskRunRequest request, JobCreated job, HashSet<string> tried, string error, string? failure, TimeSpan pause,
        DateTimeOffset since, CancellationToken failing, CancellationToken ct)
    {
        var retryAt = time.GetUtcNow() + pause;
        bool Paused(QuotaOut o, DateTimeOffset now) =>
            now < retryAt && string.Equals(o.Worker, request.Subtask.Worker, StringComparison.OrdinalIgnoreCase);

        var waiting = await OutOfQuotaAsync(request, job, failure, ct).ConfigureAwait(false);
        if (failure is null && waiting.Count > 0)
            error = waiting[0].Reason;
        var told = false;
        while (waiting.Count > 0 && !failing.IsCancellationRequested)
        {
            // Out for something else by now: it does not come back by itself.
            var status = waiting.ToDictionary(o => o, o => health.GetStatus(o.Worker, o.Model));
            waiting.RemoveAll(o => status[o] is { CircuitOpenUntil: not null } now && !FailureClassifier.ComesBack(now.LastFailureReason));
            if (waiting.Count == 0)
                break;

            var settings = _options.Admission;
            var at = time.GetUtcNow();
            var left = settings.MaxWaitHours > 0 ? since + TimeSpan.FromHours(settings.MaxWaitHours) - at : TimeSpan.MaxValue;
            if (left <= TimeSpan.Zero)
                break;

            DateTimeOffset? BackAt(QuotaOut o) =>
                Paused(o, at) && !(status[o].CircuitOpenUntil > retryAt) ? retryAt : status[o].CircuitOpenUntil;
            var first = waiting.MinBy(o => BackAt(o) ?? DateTimeOffset.MaxValue)!;
            var until = BackAt(first);
            if (!told)
            {
                ct.ThrowIfCancellationRequested();
                told = true;
                await store.AppendAsync(request.JobId, JobEventTypes.SubtaskWaiting,
                    new SubtaskWaiting(request.Subtask.Id, first.Worker, status[first].LastFailureReason ?? first.Reason, until),
                    new EventScope(request.JobId, null), CancellationToken.None).ConfigureAwait(false);
            }

            var delay = TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds));
            if (until - at < delay)
                delay = TimeSpan.FromSeconds(Math.Max(1, (until.Value - at).TotalSeconds));
            using (var wake = CancellationTokenSource.CreateLinkedTokenSource(ct, failing))
            {
                try
                {
                    await Task.Delay(delay < left ? delay : left, time, wake.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }
            }
            if (failing.IsCancellationRequested)
                break;

            foreach (var candidate in waiting.ToList())
            {
                // Of the subtasks waiting for the same worker, one takes the probe and the others wait for what it finds.
                if (Paused(candidate, time.GetUtcNow()) || !health.TryAcquire(candidate.Worker, candidate.Model))
                    continue;
                var choice = await ChooseBackAsync(request, job, candidate, tried.Count + 1, ct).ConfigureAwait(false);
                var runs = choice.Proceed && string.Equals(choice.Route.Worker, candidate.Worker, StringComparison.OrdinalIgnoreCase);
                if (!runs)
                    // An outcome that says nothing of the provider only gives the probe back.
                    health.RecordFailure(candidate.Worker, "not run", candidate.Model);
                if (choice.Proceed)
                {
                    tried.Remove(choice.Route.Worker);
                    tried.RemoveWhere(w => health.IsAvailable(w)
                        && waiting.Any(o => string.Equals(o.Worker, w, StringComparison.OrdinalIgnoreCase)));
                    return new QuotaWait(choice, error, told);
                }
                // The reading of a quota that just came back may be late; a budget does not come back.
                if (!IsQuotaStop(choice.StopReason))
                    waiting.Remove(candidate);
            }
        }
        return new QuotaWait(null, error, told);
    }

    /// <summary>The policy's word on a worker whose quota came back: the budget may have changed during the wait.</summary>
    private async Task<PolicyChoice> ChooseBackAsync(
        SubtaskRunRequest request, JobCreated job, QuotaOut back, int attempt, CancellationToken ct)
    {
        // The worker the subtask already had keeps its model and effort.
        var route = string.Equals(back.Worker, request.Subtask.Worker, StringComparison.OrdinalIgnoreCase) ? request.Route : null;
        var choice = await _policy.ChooseAsync(
            new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id, attempt, 0,
                back.Worker, route?.Model, route?.Effort, [back.Worker], job.ForceClaude,
                route?.Reason ?? (attempt > 1 ? RouteReasons.WorkerFallback : RouteReasons.Plan), Complexity: job.Decision?.Complexity),
            ct).ConfigureAwait(false);
        return route is not null && choice.Proceed && string.Equals(choice.Route.Worker, back.Worker, StringComparison.OrdinalIgnoreCase)
            ? choice with { Route = route }
            : choice;
    }

    /// <summary>A task cancelled while it runs deletes its branch; cancelled between two workers, nobody else would.</summary>
    private async Task DropBranchAsync(string repo, string branch, string subtaskId)
    {
        try
        {
            if (worktrees is not null)
                await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not delete the branch {Branch} of the cancelled subtask {SubtaskId}", branch, subtaskId);
        }
    }

    /// <summary>
    /// The shutdown reaches a running task as a cancel, which deletes its branch: it comes back at the partial work, for the
    /// resume to continue.
    /// </summary>
    private async Task KeepPartialAsync(SubtaskRunRequest request, string partial)
    {
        try
        {
            if (worktrees is not null
                && !await worktrees.BranchExistsAsync(request.RepoPath, request.Branch, CancellationToken.None).ConfigureAwait(false))
                await worktrees.CreateBranchAsync(request.RepoPath, request.Branch, partial, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not keep the partial work of the subtask {SubtaskId} on {Branch}", request.Subtask.Id, request.Branch);
        }
    }

    /// <summary>The files of the subtask at the base commit, for its prompt; null for a question or when there is none.</summary>
    private async Task<string?> BuildContextPacketAsync(
        SubtaskRunRequest request, IReadOnlySet<string> staleFiles, string? repoMap, CancellationToken ct)
    {
        if (request.Question || !_options.ContextPacket.Enabled)
            return null;
        var subtask = request.Subtask;
        // The worker before changed them: the prompt names them, and the base no longer has what the next one will find.
        if (request.Continues is { } prior)
        {
            var changed = prior.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
            subtask = subtask with
            {
                Files = [.. subtask.Files.Where(f => !changed.Contains(ContextPacket.Normalize(f)))],
                ContextFiles = subtask.ContextFiles?.Where(f => !changed.Contains(ContextPacket.Normalize(f))).ToList(),
            };
        }
        try
        {
            return await ContextPacket.BuildAsync(
                    subtask, ContextPacket.GitReader(request.RepoPath, request.BaseCommit), staleFiles, repoMap,
                    _options.ContextPacket, ct)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Without the packet the worker reads the files itself.
            return null;
        }
    }

    /// <summary>The request with the packet, unless the prompt would no longer fit the window of its worker.</summary>
    private SubtaskRunRequest WithContextPacket(SubtaskRunRequest request, JobCreated job, string? packet)
    {
        if (packet is null)
            return request;
        var full = request with { ContextPacket = packet };
        var tokens = Math.Max(job.PromptTokens ?? 0, TokenEstimator.Estimate(SubtaskPrompt.Build(full), _context.CharsPerToken));
        return WorkerTooSmall(full.Subtask.Worker, tokens) ? request : full;
    }

    /// <summary>
    /// Runs the subtask holding a quota reservation for its estimated cost, so that parallel runs see each other's
    /// headroom; the reservation is always released, whatever the run does.
    /// </summary>
    private async Task<SubtaskOutcome> RunReservedAsync(SubtaskRunRequest request, CancellationToken ct, StartTurn? turn = null)
    {
        QuotaReservation? held = null;
        try
        {
            if (reservations is not null)
            {
                var worker = request.Subtask.Worker;
                var estimate = 0m;
                if (budget is not null)
                {
                    try
                    {
                        estimate = await budget.EstimateCostAsync(worker, ct).ConfigureAwait(false);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // An estimate that cannot be read must not stop the run.
                    }
                }
                // With fitted token weights the run also holds its expected share of the subscription windows.
                QuotaEstimate? quota = null;
                if (quotaWeights is not null)
                {
                    try
                    {
                        quota = await quotaWeights.EstimateAsync(worker, ct).ConfigureAwait(false);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // No estimate, no hold.
                    }
                }
                // Without fitted weights a subscription run still holds a conservative default, scaled by its effort.
                var md = _options.Router.Multidimensional;
                if (quota is null && !string.Equals(md.Mode, RoutingModes.Legacy, StringComparison.OrdinalIgnoreCase)
                    && catalog?.Get(worker).Billing == WorkerBilling.Subscription)
                {
                    var factor = ShadowPriceCalculator.EffortMultiplier(request.Effort, md);
                    quota = new QuotaEstimate(md.DefaultFiveHourPoints * factor, md.DefaultSevenDayPoints * factor);
                }
                held = reservations.Reserve(QuotaScopes.For(_options, worker), worker, estimate, quota);
            }
            return await (turn is null ? runner.RunAsync(request, ct) : runner.RunAsync(request, turn, ct)).ConfigureAwait(false);
        }
        finally
        {
            if (held is not null)
                reservations!.Release(held);
        }
    }

    /// <summary>
    /// Asked to the health tracker, not to the catalog: the catalog keeps a limited worker when it is the only candidate.
    /// A false result reserves the probe of a half-open circuit.
    /// </summary>
    private bool IsCircuitOpen(string worker, string? model) => health is not null && !health.TryAcquire(worker, model);

    /// <summary>True when the worker declares a context window that cannot hold the prompt.</summary>
    private bool WorkerTooSmall(string worker, int tokens) =>
        catalog is not null && !ContextFit.Fits(catalog.Get(worker), tokens, _context);

    /// <param name="largerThan">Context window the candidate must exceed; a candidate of unknown size is accepted.</param>
    /// <param name="promptTokens">Estimated size of the prompt; candidates whose window cannot hold it are left out.</param>
    /// <param name="failure">Reason of the failure that asks for the swap; a provider failure opens an explicit pool to the whole catalog.</param>
    private async Task<PolicyChoice?> TryPickFallbackAsync(
        SubtaskRunRequest request, JobCreated job, HashSet<string> tried, int? largerThan, int? promptTokens, CancellationToken ct,
        string? failure = null)
    {
        if (catalog is null)
            return null;

        var md = _options.Router.Multidimensional;
        if (_selector is not null && md.IsActiveFor(RouteAction.Subtask))
            return await PickWithSelectorAsync(request, job, tried, largerThan, promptTokens, failure, ct).ConfigureAwait(false);

        var legacy = await LegacyPickFallbackAsync(request, job, tried, largerThan, promptTokens, ct, failure).ConfigureAwait(false);
        if (_selector is not null && string.Equals(md.Mode, RoutingModes.Shadow, StringComparison.OrdinalIgnoreCase))
        {
            var shadowRequest = BuildSelection(request, job, tried, largerThan, promptTokens, failure, Candidates(job, failure, widen: false));
            await RouteShadow.TryRecordAsync(_selector, _shadowSink, shadowRequest, request.JobId, request.Subtask.Id,
                legacy?.Route.Worker ?? "", legacy?.Route.Model, legacy?.Route.Effort, applied: false, ct).ConfigureAwait(false);
        }
        return legacy;
    }

    /// <summary>A run of a comparison measures its own workers: another one would finish the work in the name of the arm.</summary>
    private static bool KeepsItsWorkers(JobCreated job) => job.Paired is { } paired && paired.Arm != GoldenService.Arm;

    /// <summary>
    /// Whether a provider that refuses opens the rest of the catalog to a job whose workers were named. Never in a chat: the
    /// user picked who answers, and another worker would spend a quota they did not choose to spend.
    /// </summary>
    private static bool MayLeaveItsWorkers(JobCreated job) =>
        job.Decision?.AutoWorkers != true && !KeepsItsWorkers(job) && !job.Chat;

    private IReadOnlyList<string> Candidates(JobCreated job, string? failure, bool widen)
    {
        if (catalog is null)
            return [];
        if (job.Decision?.AutoWorkers == true)
            return Unreserved(catalog.All, job).Select(e => e.Name).ToList();
        // The explicit pool has nobody left and the provider itself refused: the rest of the catalog may still do the work.
        return widen && failure is not null && IsProviderFailure(failure)
            ? Unreserved(catalog.All, job).Where(e => !e.Direct).Select(e => e.Name).ToList()
            : job.AllowedWorkers;
    }

    /// <summary>Without the workers kept for complex tasks, unless the job is one.</summary>
    private IEnumerable<WorkerEntry> Unreserved(IEnumerable<WorkerEntry> entries, JobCreated job) =>
        entries.Where(e => !ReservedWorkers.Blocks(e.Name, _options, job.Decision?.Complexity, job.ForceClaude));

    private RouteSelectionRequest BuildSelection(
        SubtaskRunRequest request, JobCreated job, HashSet<string> tried, int? largerThan, int? promptTokens, string? failure,
        IReadOnlyList<string> candidates)
    {
        var current = request.Subtask.Worker;
        var pool = candidates
            .Where(w => largerThan is null || catalog!.Get(w).MaxContextTokens is not { } max || max > largerThan)
            .ToList();
        var excluded = tried.Append(current).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new RouteSelectionRequest(
            RouteAction.Subtask, request.RepoPath, pool, job.ForceClaude, promptTokens, tried.Count + 1,
            current, request.Model, request.Effort, null, excluded, _options.Lead.PlanSkipSignals, IsFailover: true);
    }

    /// <summary>
    /// Failover chosen by the unified selector. A circuit that is open or a quota that is spent never comes back: when the
    /// selector finds nobody the subtask has no other worker, and the catalog is not asked again.
    /// </summary>
    private async Task<PolicyChoice?> PickWithSelectorAsync(
        SubtaskRunRequest request, JobCreated job, HashSet<string> tried, int? largerThan, int? promptTokens, string? failure,
        CancellationToken ct)
    {
        var selection = BuildSelection(request, job, tried, largerThan, promptTokens, failure, Candidates(job, failure, widen: false));
        RouteSelectionResult result;
        try
        {
            result = await _selector!.SelectAsync(selection, ct).ConfigureAwait(false);
            if (!result.Found && MayLeaveItsWorkers(job) && failure is not null && IsProviderFailure(failure))
            {
                selection = BuildSelection(request, job, tried, largerThan, promptTokens, failure, Candidates(job, failure, widen: true));
                result = await _selector.SelectAsync(selection, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        PolicyChoice? chosen = null;
        var selected = result.Selected;
        if (result.Found && selected is not null)
        {
            var choice = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id, tried.Count + 1, 0,
                    selected.Provider, selected.Model, selected.Effort, [selected.Provider], job.ForceClaude, RouteReasons.WorkerFallback, Complexity: job.Decision?.Complexity),
                ct).ConfigureAwait(false);
            if (choice.Proceed && !tried.Contains(choice.Route.Worker)
                && !IsCircuitOpen(choice.Route.Worker, choice.Route.Model))
                chosen = choice;
        }

        // The comparison is the record of why nobody was chosen (BlockReason) as well as of who was.
        if (_shadowSink is not null)
        {
            try
            {
                await _shadowSink.RecordAsync(
                    RouteShadow.Compare(selection, result, request.JobId, request.Subtask.Id,
                        request.Subtask.Worker, request.Model, request.Effort, applied: chosen is not null),
                    ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A record that cannot be written must not stop the failover.
            }
        }

        if (chosen is null)
            return null;
        var route = chosen.Route with
        {
            Action = nameof(RouteAction.Subtask),
            ShadowPrice = result.Ranked.FirstOrDefault(r => ReferenceEquals(r.Candidate, selected))?.ShadowPrice,
        };
        return chosen with { Route = route };
    }

    /// <summary>
    /// True when the configured lead is a free-tier worker: the lead plan penalty then does not steer work away from plan-needing workers.
    /// </summary>
    private bool LeadIsFree() =>
        catalog is not null && catalog.Get(_options.Lead.Provider).Billing == WorkerBilling.Free;

    private async Task<PolicyChoice?> LegacyPickFallbackAsync(
        SubtaskRunRequest request, JobCreated job, HashSet<string> tried, int? largerThan, int? promptTokens, CancellationToken ct,
        string? failure = null)
    {
        if (catalog is null)
            return null;

        var autoWorkers = job.Decision?.AutoWorkers == true;
        var providerFailure = failure is not null && IsProviderFailure(failure);
        var preferNonDirect = !job.Question && (!job.SkipPlan || job.Caller?.Plan is not null);
        var rank = new RankContext(
            DshPrice: _options.Lead.DshPrice, At: DateTimeOffset.UtcNow, Health: health, PreferNonDirect: preferNonDirect,
            PlanSkipSignals: _options.Lead.PlanSkipSignals,
            // Whatever just failed needs a stronger worker before a free one.
            Simple: false, Order: _options.Router.OrderFor(false), LeadIsFree: LeadIsFree());

        async Task<IReadOnlyList<WorkerEntry>?> OrderedAsync(IEnumerable<string> names)
        {
            var rawPool = names
                .Where(w => !string.Equals(w, request.Subtask.Worker, StringComparison.OrdinalIgnoreCase) && !tried.Contains(w))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (rawPool.Count == 0)
                return [];

            Eligibility eligibility;
            try
            {
                eligibility = await catalog.EligibleAsync(rawPool, job.ForceClaude, ct, promptTokens).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return null;
            }

            var hardExcluded = new HashSet<string>(
                eligibility.Excluded
                    .Where(x => (WorkerExclusions.CannotRun(x.Reason) || x.Reason == WorkerExclusions.CircuitOpen))
                    .Select(x => x.Name),
                StringComparer.OrdinalIgnoreCase);

            return ProviderRanking.Rank(
                eligibility.Eligible
                    .Where(e => !hardExcluded.Contains(e.Name) && !tried.Contains(e.Name))
                    .Where(e => health?.IsAvailable(e.Name) != false)
                    .Where(e => largerThan is null || e.MaxContextTokens is null || e.MaxContextTokens > largerThan),
                rank);
        }

        var ordered = await OrderedAsync(autoWorkers ? Unreserved(catalog.All, job).Select(e => e.Name) : job.AllowedWorkers).ConfigureAwait(false);
        if (ordered is null)
            return null;
        // The explicit pool has nobody left and the provider itself refused: the rest of the catalog may still do the work.
        if (ordered.Count == 0 && providerFailure && MayLeaveItsWorkers(job))
        {
            ordered = await OrderedAsync(Unreserved(catalog.All, job).Where(e => !e.Direct).Select(e => e.Name)).ConfigureAwait(false);
            if (ordered is null)
                return null;
        }

        foreach (var candidate in ordered)
        {
            var choice = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Subtask, request.JobId, request.Subtask.Id, tried.Count + 1, 0,
                    candidate.Name, null, null, [candidate.Name], job.ForceClaude, RouteReasons.WorkerFallback, Complexity: job.Decision?.Complexity),
                ct).ConfigureAwait(false);
            if (choice.Proceed && !tried.Contains(choice.Route.Worker)
                && !IsCircuitOpen(choice.Route.Worker, choice.Route.Model))
                return choice;
        }

        return null;
    }

    internal static bool IsProviderFailure(string reason) =>
        reason.StartsWith(FreeLimits.NoRoute, StringComparison.Ordinal)
        || FailureClassifier.Classify(reason).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited
            or FailureClass.ProviderAuthOrBilling or FailureClass.TransientInfra;

    /// <summary>
    /// The rendered handoff of the subtask's scout, or null when it gave none. A scout that fails never fails the subtask.
    /// </summary>
    private async Task<string?> RunScoutAsync(SubtaskRunRequest request, JobCreated job, string? repoMap, CancellationToken ct)
    {
        try
        {
            var handoff = await _scout!.ScoutAsync(request.JobId, job, request.Subtask, repoMap, ct).ConfigureAwait(false);
            if (handoff is null)
                return null;
            var text = ScoutHandoffFormat.Render(handoff, _options.Scout.MaxHandoffChars);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Reviews the subtask's own diff, with a clean context (the subtask, not the whole request), before its dependents are
    /// released. Blocking findings go to the repair engine on the subtask's branch; a repair that fails fails the subtask.
    /// A review that cannot be made never blocks.
    /// </summary>
    private async Task<(SubtaskOutcome Outcome, string? Cause, string? Detail)> WaveReviewAsync(
        SubtaskRunRequest request, JobCreated job, SubtaskOutcome outcome, int subtaskCount, CancellationToken ct)
    {
        var o = _options.WaveReview;
        if (!o.Enabled || _waveCritic is null || worktrees is null || subtaskCount < o.MinSubtasks)
            return (outcome, null, null);

        var subtask = request.Subtask;
        Task Record(string? critic, int blocking, bool repaired, string? reason) =>
            store.AppendAsync(request.JobId, JobEventTypes.WaveReviewed, new WaveReviewed(subtask.Id, critic, blocking, repaired, reason),
                new EventScope(request.JobId, subtask.Id), CancellationToken.None);

        CriticReview? review;
        string? noReview = null;
        try
        {
            var diff = await worktrees.DiffAsync(
                request.RepoPath, request.BaseCommit, request.Branch, ct, subtask.Files.Count > 0 ? subtask.Files : null)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(diff))
            {
                await Record(null, 0, false, "empty diff").ConfigureAwait(false);
                return (outcome, null, null);
            }

            var prompt = $"{subtask.Title}\n\n{subtask.Description}\n\nDone when: {subtask.Acceptance}";
            review = await _waveCritic.ReviewAsync(
                new CriticRequest(request.RepoPath, prompt, diff, subtask.Worker, request.Branch, OnNoReview: why => noReview = why), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await Record(null, 0, false, $"the review failed: {ex.Message}").ConfigureAwait(false);
            return (outcome, null, null);
        }

        if (review is null)
        {
            await Record(null, 0, false, noReview ?? CriticStep.NoReview).ConfigureAwait(false);
            return (outcome, null, null);
        }

        var blocking = review.Findings
            .Where(f => string.Equals(f.Severity, "blocking", StringComparison.OrdinalIgnoreCase))
            .Select(f => $"[{f.Severity}] {(string.IsNullOrEmpty(f.File) ? "" : f.File + ": ")}{f.Message}")
            .ToList();
        if (blocking.Count == 0)
        {
            await Record(review.Provider, 0, false, null).ConfigureAwait(false);
            return (outcome, null, null);
        }

        var fixedUp = await RepairForReviewAsync(request, job, blocking, ct).ConfigureAwait(false);
        if (fixedUp.Succeeded)
        {
            await Record(review.Provider, blocking.Count, true, null).ConfigureAwait(false);
            return (new SubtaskOutcome(outcome.SubtaskId, outcome.TaskId, true, null, fixedUp.Commit ?? outcome.Commit,
                Report: outcome.Report, ChangedFiles: outcome.ChangedFiles, Handoff: outcome.Handoff, Partial: outcome.Partial), null, null);
        }

        await Record(review.Provider, blocking.Count, false, fixedUp.Cause ?? fixedUp.Reason ?? NeedsHuman).ConfigureAwait(false);
        var found = $"review found blocking problems:\n{string.Join('\n', blocking)}";
        return (new SubtaskOutcome(outcome.SubtaskId, outcome.TaskId, false, fixedUp.Cause ?? NeedsHuman, outcome.Commit,
                ChangedFiles: outcome.ChangedFiles, DeadEnds: fixedUp.DeadEnds, NeedsUser: fixedUp.Cause is not null),
            fixedUp.Cause ?? fixedUp.Reason, WithNote(found, RepairNote(fixedUp, found)));
    }

    private const int RepairTailLines = 20;

    /// <summary>What the repair could not get past, for the detail of the failure; null when it said nothing.</summary>
    private static string? RepairNote(RepairOutcome repaired, string original)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(repaired.LastReason))
            lines.Add($"repair: {repaired.LastReason}");
        var tail = repaired.LastOutput.TakeLast(RepairTailLines).ToList();
        // A repair that made no attempt hands back the lines it was given, which the original reason already has.
        if (tail.Any(l => !original.Contains(l.Trim(), StringComparison.Ordinal)))
            lines.AddRange(tail);
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    private static string? WithNote(string? reason, string? note) => note is null ? reason : $"{reason}\n{note}";

    private Task<RepairOutcome> RepairForReviewAsync(SubtaskRunRequest request, JobCreated job, IReadOnlyList<string> blocking, CancellationToken ct) =>
        repair.RepairAsync(
            new RepairRequest(
                request.JobId, request.Subtask.Id, RepairKind.CriticFeedback, request.RepoPath, request.Branch,
                SubtaskPrompt.Build(request), request.Subtask.Worker, request.BuildCommand ?? "",
                [], blocking, [], null, request.Model, request.Effort, job.AllowedWorkers, job.ForceClaude, request.BaseCommit),
            null, ct);

    private async Task<(SubtaskOutcome Outcome, string? Note)> RepairAsync(
        SubtaskRunRequest request, JobCreated job, SubtaskOutcome failed, CancellationToken ct)
    {
        var reason = failed.Reason ?? "";
        var isBuild = reason.StartsWith(BuildFailedPrefix, StringComparison.Ordinal);
        var tail = isBuild
            ? reason[BuildFailedPrefix.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();
        var kind = isBuild ? RepairKind.SubtaskBuild
            : reason.StartsWith(WorkerFailures.MaxSteps, StringComparison.Ordinal) || reason.StartsWith(WorkerFailures.Stuck, StringComparison.Ordinal)
                ? RepairKind.SubtaskMaxSteps
            : RepairKind.SubtaskNoChanges;
        request = request with
        {
            Prior = await PriorWork.ReadCorrectionsAsync(store, request.JobId, request.Subtask.Id).ConfigureAwait(false),
        };
        var repairRequest = new RepairRequest(
            request.JobId,
            request.Subtask.Id,
            kind,
            request.RepoPath,
            request.Branch,
            SubtaskPrompt.Build(request),
            request.Subtask.Worker,
            request.BuildCommand ?? "",
            failed.ChangedFiles ?? [],
            tail,
            [],
            null,
            request.Model,
            request.Effort,
            job.AllowedWorkers,
            job.ForceClaude,
            request.BaseCommit);
        var repaired = await repair.RepairAsync(repairRequest, null, ct).ConfigureAwait(false);
        if (repaired is { Succeeded: true, NoChanges: true })
        {
            // The job's state only learns that a subtask changed nothing from the end of a task. It goes in the job's stream:
            // the failed task's own stays as it ran.
            var ended = repaired.DoneOutside ? WorkerFailures.DoneOutsideWarning : WorkerFailures.NoChangesWarning;
            var warning = repaired.LastReason is { } why ? $"{ended}: {why}" : ended;
            await store.AppendAsync(request.JobId, EventTypes.TaskCompleted, new TaskCompleted(true, false, warning, NoChanges: true, DoneOutside: repaired.DoneOutside),
                new EventScope(request.JobId, request.Subtask.Id), CancellationToken.None).ConfigureAwait(false);
            return (new SubtaskOutcome(failed.SubtaskId, failed.TaskId, true, null, failed.Commit, NoChanges: true), null);
        }
        return repaired.Succeeded
            ? (new SubtaskOutcome(failed.SubtaskId, failed.TaskId, true, null, repaired.Commit ?? failed.Commit), null)
            : (new SubtaskOutcome(failed.SubtaskId, failed.TaskId, false, repaired.Cause ?? NeedsHuman, failed.Commit,
                ChangedFiles: failed.ChangedFiles, DeadEnds: repaired.DeadEnds, NeedsUser: repaired.Cause is not null), RepairNote(repaired, reason));
    }

    /// <summary>
    /// Job ids are UUIDv7, whose first 8 hex digits are a timestamp shared by jobs created within about a minute;
    /// the last 8 are random, so they keep branch names unique across jobs.
    /// </summary>
    public static string BranchName(string jobId, string subtaskId) =>
        JobIntegrator.BranchPrefix(jobId) + subtaskId;

    private const int MaxDependencyReportChars = 800;

    /// <summary>What the direct dependencies reported when they finished; null when none did.</summary>
    private static string? DependencyReportsFor(
        Subtask subtask, Dictionary<string, Subtask> byId, Dictionary<string, string> reports)
    {
        var blocks = subtask.DependsOn
            .Distinct()
            .Where(reports.ContainsKey)
            .Select(id =>
            {
                var text = reports[id].Trim();
                // The report closes the message, so a long one keeps its end.
                if (text.Length > MaxDependencyReportChars)
                    text = "..." + text[^MaxDependencyReportChars..];
                return $"### {id}: {byId[id].Title}\n{text}";
            })
            .ToList();
        return blocks.Count == 0 ? null : string.Join("\n\n", blocks);
    }

    /// <summary>Branches of all direct and transitive dependencies, in topological order.</summary>
    private static IReadOnlyList<string> MergeBranchesFor(
        Subtask subtask,
        Dictionary<string, Subtask> byId,
        IReadOnlyList<string> topo,
        Dictionary<string, string> branchOf)
    {
        var deps = TransitiveDependencies(subtask, byId);
        return topo.Where(deps.Contains).Select(id => branchOf[id]).ToList();
    }

    private static HashSet<string> TransitiveDependencies(Subtask subtask, Dictionary<string, Subtask> byId)
    {
        var result = new HashSet<string>();
        var stack = new Stack<string>(subtask.DependsOn);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!result.Add(id) || !byId.TryGetValue(id, out var dep))
                continue;
            foreach (var d in dep.DependsOn)
                stack.Push(d);
        }
        return result;
    }

    /// <summary>
    /// The plan's subtasks by scheduling priority: those with the longest chain of subtasks still waiting on them (the
    /// critical path of the DAG) first, then those with the most dependents, direct and transitive; ties keep the plan's order.
    /// A subtask nothing depends on goes last, so it never delays the ones that unblock others.
    /// </summary>
    public static IReadOnlyList<string> PriorityOrder(Plan plan)
    {
        var ids = plan.Subtasks.Select(s => s.Id).ToList();
        var dependents = ids.ToDictionary(id => id, _ => new List<string>());
        foreach (var s in plan.Subtasks)
        {
            foreach (var dep in s.DependsOn)
            {
                if (dependents.TryGetValue(dep, out var list) && !list.Contains(s.Id))
                    list.Add(s.Id);
            }
        }

        var depth = new Dictionary<string, int>();
        int Depth(string id, HashSet<string> visiting)
        {
            if (depth.TryGetValue(id, out var known))
                return known;
            // A cycle is rejected where the order is built; here it only must not loop.
            if (!visiting.Add(id))
                return 0;
            var below = dependents[id].Count == 0 ? 0 : dependents[id].Max(d => Depth(d, visiting));
            visiting.Remove(id);
            return depth[id] = 1 + below;
        }

        int Weight(string id)
        {
            var seen = new HashSet<string>();
            var stack = new Stack<string>(dependents[id]);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                if (!seen.Add(d))
                    continue;
                foreach (var dd in dependents[d])
                    stack.Push(dd);
            }
            return seen.Count;
        }

        return [.. ids.OrderByDescending(id => Depth(id, []))
            .ThenByDescending(Weight)
            .ThenBy(id => ids.IndexOf(id))];
    }

    private static IReadOnlyList<string> TopologicalOrder(Plan plan)
    {
        var byId = plan.Subtasks.ToDictionary(s => s.Id);
        var indegree = byId.ToDictionary(kv => kv.Key, kv => kv.Value.DependsOn.Count);
        var queue = new Queue<string>(byId.Where(kv => indegree[kv.Key] == 0).Select(kv => kv.Key));
        var order = new List<string>();
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            order.Add(id);
            foreach (var s in byId.Values)
            {
                if (s.DependsOn.Contains(id))
                {
                    indegree[s.Id]--;
                    if (indegree[s.Id] == 0)
                        queue.Enqueue(s.Id);
                }
            }
        }
        if (order.Count != byId.Count)
            throw new InvalidOperationException("Cycle in plan dependencies");
        return order;
    }
}
