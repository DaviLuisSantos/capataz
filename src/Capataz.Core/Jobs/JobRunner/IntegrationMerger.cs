using Capataz.Core.Events;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>Merges the branches of the completed subtasks into the integration branch, repairing the conflicts.</summary>
internal sealed class IntegrationMerger(
    JobEventLog eventLog, JobEnder ender, JobIntegrator integrator, IntegrationRepair repairs, WorktreeManager worktrees, DataPaths paths)
{
    /// <summary>The integrated branch; null after writing the terminal event of a job that stopped here.</summary>
    internal async Task<IntegratedCommit?> MergeAsync(
        JobDelivery delivery, Plan plan, CancellationToken ct, CancellationToken shutdown)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var ordered = TopologicalBranches(jobId, plan, delivery.Completed);
        if (delivery.Integrated is { } ready && await IntegratedAsync(jobId, job, ready, ordered).ConfigureAwait(false) is { } done)
            return done;
        var workerOf = plan.Subtasks.ToDictionary(s => JobScheduler.BranchName(jobId, s.Id), s => s.Worker);

        var outcome = await integrator.IntegrateAsync(
            new IntegrationRequest(jobId, job.RepoPath, job.BaseRef, job.BaseCommit, ordered), ct).ConfigureAwait(false);
        if (outcome.Status == IntegrationStatus.Cancelled)
        {
            await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
            return null;
        }

        var branch = outcome.Branch;
        var commit = outcome.Commit ?? job.BaseCommit;
        var repaired = false;
        while (outcome.Status == IntegrationStatus.Conflict)
        {
            var conflictBranch = outcome.ConflictBranch ?? throw new InvalidOperationException("The integration conflict has no branch.");
            var request = new RepairRequest(
                jobId, null, RepairKind.IntegrationConflict, job.RepoPath, branch, delivery.OriginalPrompt,
                workerOf.GetValueOrDefault(conflictBranch, delivery.DefaultWorker), job.BuildCommand ?? "",
                [], [], outcome.ConflictFiles, conflictBranch);
            var repair = await repairs.RepairAsync(request, ct).ConfigureAwait(false);
            if (!IntegrationRepair.Succeeded(repair))
            {
                await ender.FailNeedsHumanAsync(jobId, job, delivery.Completed, $"merge of {conflictBranch} conflicted and could not be repaired", repair.LastOutput, repair.Cause, repair.LastReason).ConfigureAwait(false);
                return null;
            }

            repaired = true;
            var remaining = ordered.SkipWhile(b => b != conflictBranch).Skip(1).ToList();
            var next = await MergeRemainingAsync(jobId, job.RepoPath, branch, remaining, ct).ConfigureAwait(false);
            commit = next.Commit;
            outcome = new IntegrationOutcome(
                next.ConflictBranch is null ? IntegrationStatus.Merged : IntegrationStatus.Conflict,
                branch, commit, next.ConflictBranch, next.ConflictFiles);
        }

        if (repaired)
            await eventLog.AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit)).ConfigureAwait(false);

        return new IntegratedCommit(branch, commit);
    }

    /// <summary>
    /// The integration branch on the commit the subtasks were merged into while the job ran; null when it is not usable,
    /// which leaves them to be merged here.
    /// </summary>
    private async Task<IntegratedCommit?> IntegratedAsync(string jobId, JobCreated job, string commit, IReadOnlyList<string> ordered)
    {
        var branch = JobIntegrator.BranchName(jobId);
        if (await worktrees.BranchExistsAsync(job.RepoPath, branch, CancellationToken.None).ConfigureAwait(false))
            return null;
        foreach (var subtask in ordered)
        {
            if (await worktrees.BranchTipAsync(job.RepoPath, subtask, CancellationToken.None).ConfigureAwait(false) is not { } tip
                || !await worktrees.IsAncestorAsync(job.RepoPath, tip, commit, CancellationToken.None).ConfigureAwait(false))
                return null;
        }
        await eventLog.AppendAsync(jobId, JobEventTypes.IntegrationStarted, new IntegrationStarted(branch, ordered)).ConfigureAwait(false);
        await worktrees.CreateBranchAsync(job.RepoPath, branch, commit, CancellationToken.None).ConfigureAwait(false);
        await eventLog.AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit)).ConfigureAwait(false);
        return new IntegratedCommit(branch, commit);
    }

    private sealed record ContinueResult(string Commit, string? ConflictBranch, IReadOnlyList<string> ConflictFiles);

    /// <summary>Merges the remaining branches onto the (repaired) integration branch; stops, uncommitted, at the first conflict.</summary>
    private async Task<ContinueResult> MergeRemainingAsync(
        string jobId, string repo, string branch, IReadOnlyList<string> remaining, CancellationToken ct)
    {
        var tip = await worktrees.BranchTipAsync(repo, branch, ct).ConfigureAwait(false)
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
            foreach (var merge in await worktrees.OutermostAsync(repo, remaining, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                var conflicts = await worktrees.StartMergeAsync(path, merge, ct).ConfigureAwait(false);
                if (conflicts.Count > 0)
                {
                    await eventLog.AppendAsync(jobId, JobEventTypes.IntegrationConflict, new IntegrationConflict(merge, conflicts)).ConfigureAwait(false);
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
}
