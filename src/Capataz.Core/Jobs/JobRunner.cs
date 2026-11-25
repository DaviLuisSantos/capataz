using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Drives one job: asks the lead for a plan (up to two attempts), validates it, runs it, integrates the subtask branches,
/// verifies the integration (repairing it when needed) and writes the terminal event. A question job only runs the
/// plan: its branches are deleted and nothing is integrated, verified, repaired or escalated. A job whose subtasks all
/// succeeded without changing any file is not integrated or verified either.
/// </summary>
public sealed class JobRunner(
    ILead lead,
    JobScheduler scheduler,
    IEventStore store,
    IOptions<CapatazOptions> options,
    ILogger<JobRunner> logger,
    JobIntegrator integrator,
    JobVerifier verifier,
    IRepairEngine repairEngine,
    WorktreeManager worktrees,
    DataPaths paths,
    IBudgetGuard? budget = null,
    ILead? fallbackLead = null,
    IJobEscalator? escalator = null)
{
    public const int MaxPlanAttempts = 2;
    public const string ShutdownReason = "interrupted (server shutting down)";
    public const string CancelledReason = "cancelled";
    public const string NeedsHuman = "needs_human";

    private const string CodexLeadName = "codex";
    private const int EscalationOutputLines = 30;
    private const int PreviousAnswerMaxChars = 4000;

    private readonly GitClient _git = new();

    /// <param name="ct">Cancelled by a user cancel or by the shutdown.</param>
    /// <param name="shutdown">Tells a shutdown apart from a user cancel.</param>
    /// <param name="resume">Set when an interrupted job runs again: its saved plan is reused and finished subtasks are kept.</param>
    public async Task RunAsync(string jobId, JobCreated job, CancellationToken ct, CancellationToken shutdown, JobResume? resume = null)
    {
        IReadOnlyList<string> completed = resume?.Succeeded ?? [];
        try
        {
            var plan = resume?.Plan ?? await PlanAsync(jobId, job, ct).ConfigureAwait(false);
            if (plan is null)
                return; // plan.rejected and job.failed are already written

            if (job.PlanOnly)
            {
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], [])).ConfigureAwait(false);
                return;
            }

            var repoMap = job.Question ? await RepoMapAsync(job, ct).ConfigureAwait(false) : null;
            var result = await scheduler.RunAsync(jobId, plan, job, options.Value.SubtaskTimeoutSeconds, ct, resume?.Succeeded, repoMap).ConfigureAwait(false);
            completed = result.Completed;
            if (job.Question)
                await DeleteSubtaskBranchesAsync(jobId, job.RepoPath, plan).ConfigureAwait(false);

            if (result.Cancelled)
                await AppendCancelledAsync(jobId, completed, shutdown).ConfigureAwait(false);
            else if (result.Succeeded && job.Question)
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, completed, [], null, null)).ConfigureAwait(false);
            else if (result.Succeeded && await ChangedNothingAsync(jobId).ConfigureAwait(false))
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, completed, result.Branches)).ConfigureAwait(false);
            else if (result.Succeeded)
                await IntegrateAndFinishAsync(jobId, job, plan, result, ct, shutdown).ConfigureAwait(false);
            else
            {
                var reason = $"{result.FailureReason ?? "job failed"}; completed: [{string.Join(", ", result.Completed)}]";
                if (result.FailureKind != JobScheduler.BudgetExceeded)
                    await EscalateAsync(jobId, job, reason, []).ConfigureAwait(false);
                await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, result.Completed, result.FailureKind)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AppendCancelledAsync(jobId, completed, shutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {JobId} crashed", jobId);
            await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"internal error: {ex.Message}", completed)).ConfigureAwait(false);
        }
    }

    /// <summary>Returns the validated plan, or null after writing plan.rejected and job.failed.</summary>
    private async Task<Plan?> PlanAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        if (job.SkipPlan)
        {
            var plan = SyntheticPlan(job, await PromptForWorkersAsync(job, ct).ConfigureAwait(false));
            await AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], [])).ConfigureAwait(false);
            return plan;
        }

        var leadOptions = options.Value.Lead;
        var lean = leadOptions.Lean;
        var attempts = new List<LeadUsage>();
        string? previousError = null;

        var leadPrompt = await PromptForWorkersAsync(job, ct).ConfigureAwait(false);
        var repoMap = await RepoMapAsync(job, ct).ConfigureAwait(false);

        for (var attempt = 1; attempt <= MaxPlanAttempts; attempt++)
        {
            var active = lead;
            var useFallback = false;
            // Only a call to Claude is gated by the budget.
            if (budget is not null && !IsCodex(lead))
            {
                var decision = await budget.CheckClaudeCallAsync(jobId, job.ForceClaude, ct).ConfigureAwait(false);
                if (decision.Action == BudgetAction.Refuse)
                {
                    if (fallbackLead is null)
                    {
                        var why = decision.Reason ?? JobScheduler.BudgetExceeded;
                        await AppendAsync(jobId, JobEventTypes.JobFailed,
                            new JobFailed($"plan not requested: {why}", [], JobScheduler.BudgetExceeded)).ConfigureAwait(false);
                        return null;
                    }
                    active = fallbackLead;
                    useFallback = true;
                }
            }

            // The fallback lead picks its own model; Codex never gets a Claude model name.
            string? model = useFallback || IsCodex(active)
                ? null
                : attempt == 1 ? leadOptions.Model : leadOptions.EscalationModel ?? leadOptions.Model;

            await AppendAsync(jobId, JobEventTypes.PlanRequested, new PlanRequested(attempt, active.Name, lean, previousError)).ConfigureAwait(false);

            LeadResult result;
            try
            {
                result = await active.PlanAsync(
                    new LeadRequest(
                        job.RepoPath, leadPrompt, job.AllowedWorkers, job.BuildCommand, previousError, model, repoMap, job.PriorFailure),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new LeadResult(null, $"lead failed: {ex.Message}", new LeadUsage(null, null, 0, null, lean));
            }
            attempts.Add(result.Usage);

            if (result.Plan is null)
            {
                previousError = result.Error ?? "the lead returned no plan";
                continue;
            }

            var validation = PlanValidator.Validate(result.Plan, job.AllowedWorkers);
            if (validation.IsValid && validation.Plan is { } valid)
            {
                await AppendAsync(jobId, JobEventTypes.PlanCreated,
                    new PlanCreated(attempt, valid, validation.AddedDependencies, attempts)).ConfigureAwait(false);
                return valid;
            }
            previousError = string.Join("; ", validation.Errors);
        }

        var reason = previousError ?? "no valid plan";
        await AppendAsync(jobId, JobEventTypes.PlanRejected, new PlanRejected(reason, attempts)).ConfigureAwait(false);
        await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"plan rejected: {reason}", [])).ConfigureAwait(false);
        return null;
    }

    /// <summary>The repository map at the job's base commit, or null when it is turned off or cannot be built.</summary>
    private async Task<string?> RepoMapAsync(JobCreated job, CancellationToken ct)
    {
        var leadOptions = options.Value.Lead;
        return leadOptions.RepoMap
            ? await RepoMap.BuildAsync(_git, job.RepoPath, job.BaseCommit, leadOptions.RepoMapMaxChars, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// The text handed to the lead and to the synthetic subtask: the user's prompt, plus the earlier request when this job
    /// continues one (that request is already applied on the base this job starts from), or the earlier question and its
    /// answer. An earlier request that changed no file continues like a question: there is nothing applied, only an answer.
    /// </summary>
    private async Task<string> PromptForWorkersAsync(JobCreated job, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.ContinuesFrom))
            return job.Prompt;
        var events = await store.ReadJobAsync(job.ContinuesFrom, 0, ct).ConfigureAwait(false);
        if (events.Count == 0 || events[0].Type != JobEventTypes.JobCreated)
            return job.Prompt;
        var earlier = events[0].GetPayload<JobCreated>();
        var previous = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (!earlier.Question && !previous.NoChanges)
            return $"{job.Prompt}\n\nThis continues an earlier request that is already applied on this base: {earlier.Prompt}";

        var text = $"{job.Prompt}\n\nThis continues an earlier question: {earlier.Prompt}";
        // An answer that quotes the read-only instruction must not turn a change request into a read-only task.
        var answer = previous.Answer?.Replace(WorkerPrompts.ReadOnly, "", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(answer))
            return text;
        if (answer.Length > PreviousAnswerMaxChars)
            answer = answer[..(char.IsHighSurrogate(answer[PreviousAnswerMaxChars - 1]) ? PreviousAnswerMaxChars - 1 : PreviousAnswerMaxChars)];
        return $"{text}\n\nThe answer given to it:\n{answer}";
    }

    /// <summary>True when every subtask, including those kept by a resume, succeeded without changing any file.</summary>
    private async Task<bool> ChangedNothingAsync(string jobId)
    {
        var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        var subtasks = JobProjection.Fold(events, DateTimeOffset.UtcNow).Subtasks;
        return subtasks.Count > 0 && subtasks.All(s => s.NoChanges);
    }

    /// <summary>A question leaves nothing behind. A failed cleanup is logged and does not change the job's result.</summary>
    private async Task DeleteSubtaskBranchesAsync(string jobId, string repo, Plan plan)
    {
        foreach (var subtask in plan.Subtasks)
        {
            var branch = JobScheduler.BranchName(jobId, subtask.Id);
            try
            {
                // A question that ran in the shared worktree never created its branch.
                if (!await worktrees.BranchExistsAsync(repo, branch, CancellationToken.None).ConfigureAwait(false))
                    continue;
                await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch}", jobId, branch);
            }
        }
    }

    /// <summary>The single-subtask plan used when the user skips the lead.</summary>
    private static Plan SyntheticPlan(JobCreated job, string prompt)
    {
        var line = string.Join(' ', job.Prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var title = line.Length <= 80 ? line : line[..77].TrimEnd() + "...";
        return new Plan([
            new Subtask("main", title, prompt, [], [],
                "The request is done and the build and tests pass.", job.AllowedWorkers[0]),
        ]);
    }

    /// <summary>
    /// Merges the completed subtask branches, repairs conflicts, verifies the result with the job's test command (repairing
    /// once) and writes the terminal event. Branches are never deleted.
    /// </summary>
    private async Task IntegrateAndFinishAsync(
        string jobId, JobCreated job, Plan plan, ScheduleResult result, CancellationToken ct, CancellationToken shutdown)
    {
        var ordered = TopologicalBranches(jobId, plan, result.Completed);
        var workerOf = plan.Subtasks.ToDictionary(s => JobScheduler.BranchName(jobId, s.Id), s => s.Worker);
        var defaultWorker = plan.Subtasks.FirstOrDefault(s => result.Completed.Contains(s.Id))?.Worker ?? job.AllowedWorkers.FirstOrDefault() ?? "";

        var outcome = await integrator.IntegrateAsync(
            new IntegrationRequest(jobId, job.RepoPath, job.BaseRef, job.BaseCommit, ordered), ct).ConfigureAwait(false);
        if (outcome.Status == IntegrationStatus.Cancelled)
        {
            await AppendCancelledAsync(jobId, result.Completed, shutdown).ConfigureAwait(false);
            return;
        }

        var branch = outcome.Branch;
        var commit = outcome.Commit ?? job.BaseCommit;
        var repaired = false;
        while (outcome.Status == IntegrationStatus.Conflict)
        {
            var conflictBranch = outcome.ConflictBranch ?? throw new InvalidOperationException("The integration conflict has no branch.");
            var request = new RepairRequest(
                jobId, null, RepairKind.IntegrationConflict, job.RepoPath, branch, job.Prompt,
                workerOf.GetValueOrDefault(conflictBranch, defaultWorker), job.BuildCommand ?? "",
                [], [], outcome.ConflictFiles, conflictBranch);
            var repair = await repairEngine.RepairAsync(request, logger, ct).ConfigureAwait(false);
            if (!repair.Succeeded || repair.Commit is null)
            {
                await FailNeedsHumanAsync(jobId, job, result.Completed, $"merge of {conflictBranch} conflicted and could not be repaired", repair.LastOutput).ConfigureAwait(false);
                return;
            }

            await EnsureBranchAtAsync(job.RepoPath, branch, repair.Commit, ct).ConfigureAwait(false);
            repaired = true;
            var remaining = ordered.SkipWhile(b => b != conflictBranch).Skip(1).ToList();
            var next = await MergeRemainingAsync(jobId, job.RepoPath, branch, remaining, ct).ConfigureAwait(false);
            commit = next.Commit;
            outcome = new IntegrationOutcome(
                next.ConflictBranch is null ? IntegrationStatus.Merged : IntegrationStatus.Conflict,
                branch, commit, next.ConflictBranch, next.ConflictFiles);
        }

        if (repaired)
            await AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit)).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(job.TestCommand))
        {
            var testCommand = job.TestCommand!;
            var verification = await verifier.VerifyAsync(jobId, job.RepoPath, commit, testCommand, ct).ConfigureAwait(false);
            if (verification.Cancelled || ct.IsCancellationRequested)
            {
                await AppendCancelledAsync(jobId, result.Completed, shutdown).ConfigureAwait(false);
                return;
            }

            if (!verification.Passed)
            {
                var request = new RepairRequest(
                    jobId, null, RepairKind.IntegrationTest, job.RepoPath, branch, job.Prompt, defaultWorker, testCommand,
                    [], verification.OutputTail, [], null);
                var repair = await repairEngine.RepairAsync(request, logger, ct).ConfigureAwait(false);
                if (!repair.Succeeded || repair.Commit is null)
                {
                    await FailNeedsHumanAsync(jobId, job, result.Completed, "integration tests failed and could not be repaired",
                        repair.LastOutput.Count > 0 ? repair.LastOutput : verification.OutputTail).ConfigureAwait(false);
                    return;
                }

                await EnsureBranchAtAsync(job.RepoPath, branch, repair.Commit, ct).ConfigureAwait(false);
                commit = repair.Commit;
                verification = await verifier.VerifyAsync(jobId, job.RepoPath, commit, testCommand, ct).ConfigureAwait(false);
                if (verification.Cancelled || ct.IsCancellationRequested)
                {
                    await AppendCancelledAsync(jobId, result.Completed, shutdown).ConfigureAwait(false);
                    return;
                }
                if (!verification.Passed)
                {
                    await FailNeedsHumanAsync(jobId, job, result.Completed, "integration tests still fail after the repair", verification.OutputTail).ConfigureAwait(false);
                    return;
                }
            }
        }

        await AppendAsync(jobId, JobEventTypes.JobCompleted,
            new JobCompleted(false, result.Completed, result.Branches, branch, commit)).ConfigureAwait(false);
    }

    /// <summary>The repair engine commits on the integration branch itself; this guards the contract.</summary>
    private async Task EnsureBranchAtAsync(string repo, string branch, string commit, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{branch}", ct).ConfigureAwait(false);
        if (!string.Equals(tip, commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The repair commit {commit} is not the tip of {branch}.");
    }

    private async Task FailNeedsHumanAsync(
        string jobId, JobCreated job, IReadOnlyList<string> completed, string detail, IReadOnlyList<string> lastOutput)
    {
        logger.LogWarning("Job {JobId} needs a human: {Detail}", jobId, detail);
        await EscalateAsync(jobId, job, detail, lastOutput).ConfigureAwait(false);
        await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(NeedsHuman, completed, NeedsHuman, lastOutput)).ConfigureAwait(false);
    }

    private static bool IsCodex(ILead l) => string.Equals(l.Name, CodexLeadName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A job that skipped the plan and failed gets one planned retry as a new job. The job.escalated event is written
    /// before the terminal job.failed, so whoever reads the finished job already sees where it went.
    /// </summary>
    private async Task EscalateAsync(string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput)
    {
        if (escalator is null || job.Question || !job.SkipPlan || !job.EscalateOnFailure || !options.Value.Lead.EscalateSkipPlanFailures)
            return;

        try
        {
            var newJobId = await escalator.EscalateAsync(
                jobId, job, reason, [.. lastOutput.TakeLast(EscalationOutputLines)], CancellationToken.None).ConfigureAwait(false);
            if (newJobId is not null)
                await AppendAsync(jobId, JobEventTypes.JobEscalated, new JobEscalated(newJobId, reason)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} could not be escalated", jobId);
        }
    }

    private sealed record ContinueResult(string Commit, string? ConflictBranch, IReadOnlyList<string> ConflictFiles);

    /// <summary>Merges the remaining branches onto the (repaired) integration branch; stops, uncommitted, at the first conflict.</summary>
    private async Task<ContinueResult> MergeRemainingAsync(
        string jobId, string repo, string branch, IReadOnlyList<string> remaining, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{branch}", ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The integration branch {branch} does not exist.");
        if (remaining.Count == 0)
            return new ContinueResult(tip, null, []);

        var path = Path.Combine(paths.WorktreesDirectory, $"integ2-{jobId[^Math.Min(8, jobId.Length)..]}");
        if (Directory.Exists(path))
            await worktrees.RemoveWorktreeAsync(repo, path, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateWorktreeOnBranchAsync(repo, path, branch, ct).ConfigureAwait(false);
        try
        {
            var head = tip;
            foreach (var merge in remaining)
            {
                ct.ThrowIfCancellationRequested();
                var conflicts = await worktrees.StartMergeAsync(path, merge, ct).ConfigureAwait(false);
                if (conflicts.Count > 0)
                {
                    await AppendAsync(jobId, JobEventTypes.IntegrationConflict, new IntegrationConflict(merge, conflicts)).ConfigureAwait(false);
                    return new ContinueResult(head, merge, conflicts);
                }
                head = await worktrees.CommitMergeAsync(path, $"Merge {merge} into {branch}", ct).ConfigureAwait(false);
            }
            return new ContinueResult(head, null, []);
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(repo, path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Branches of the completed subtasks in dependency order (ties follow the plan's order).</summary>
    private static List<string> TopologicalBranches(string jobId, Plan plan, IReadOnlyList<string> completed)
    {
        var remaining = plan.Subtasks.Where(s => completed.Contains(s.Id)).ToList();
        var done = new HashSet<string>();
        var result = new List<string>();
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(s => s.DependsOn.All(d => done.Contains(d) || !completed.Contains(d))).ToList();
            if (ready.Count == 0)
                throw new InvalidOperationException("The plan has a dependency cycle.");
            foreach (var s in ready)
            {
                result.Add(JobScheduler.BranchName(jobId, s.Id));
                done.Add(s.Id);
                remaining.Remove(s);
            }
        }
        return result;
    }

    private Task AppendCancelledAsync(string jobId, IReadOnlyList<string> completed, CancellationToken shutdown) =>
        shutdown.IsCancellationRequested
            ? AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(ShutdownReason, completed))
            : AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled(CancelledReason, completed));

    // Job events are written even when the job is being cancelled.
    private Task AppendAsync<T>(string jobId, string type, T payload) =>
        store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);
}
