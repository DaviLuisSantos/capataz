using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>
/// Merges the subtask branches of a job, in order, into a dedicated integration branch created from the job's base commit.
/// The user's branch and the target repo's main are never touched: only the integration branch is created.
/// </summary>
public sealed class JobIntegrator(WorktreeManager worktrees, DataPaths paths, IEventStore store)
{
    /// <summary>Same suffix rule as <see cref="JobScheduler.BranchName"/>: the last 8 characters of the job id.</summary>
    public static string BranchName(string jobId) =>
        $"{BranchPrefix(jobId)}integration";

    /// <summary>What the names of all the branches of a job start with.</summary>
    internal static string BranchPrefix(string jobId) => $"{JobRefs.Prefix}{JobSuffix(jobId)}/";

    internal static string JobSuffix(string jobId) => jobId[^Math.Min(8, jobId.Length)..];

    /// <summary>
    /// On a conflict the merge is dropped (never committed), the integration branch keeps pointing at the last good
    /// merge and the outcome reports the conflicting branch and files; <see cref="IntegrationOutcome.Commit"/> is then
    /// that last good commit. The temporary worktree is always removed; branches are always preserved.
    /// </summary>
    public async Task<IntegrationOutcome> IntegrateAsync(IntegrationRequest r, CancellationToken ct)
    {
        var branch = BranchName(r.JobId);
        if (await worktrees.BranchExistsAsync(r.RepoPath, branch, CancellationToken.None).ConfigureAwait(false))
            throw new InvalidOperationException($"The integration branch '{branch}' already exists.");

        await AppendAsync(r.JobId, JobEventTypes.IntegrationStarted, new IntegrationStarted(branch, r.OrderedBranches)).ConfigureAwait(false);

        if (r.OrderedBranches.Count == 1)
        {
            // Single branch: no merge to make, so point the integration branch at the subtask commit (no worktree, no merge commit).
            try
            {
                ct.ThrowIfCancellationRequested();
                var commit = await worktrees.ResolveCommitAsync(r.RepoPath, r.OrderedBranches[0], ct).ConfigureAwait(false);
                if (commit is not null && await worktrees.IsAncestorAsync(r.RepoPath, r.BaseCommit, commit, ct).ConfigureAwait(false))
                {
                    await worktrees.CreateBranchAsync(r.RepoPath, branch, commit, ct).ConfigureAwait(false);
                    await AppendAsync(r.JobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit)).ConfigureAwait(false);
                    return new IntegrationOutcome(IntegrationStatus.Merged, branch, commit, null, []);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new IntegrationOutcome(IntegrationStatus.Cancelled, branch, null, null, []);
            }
        }

        if (r.OrderedBranches.Count > 1)
        {
            try
            {
                if (await MergeAllInMemoryAsync(r, branch, ct).ConfigureAwait(false) is { } merged)
                {
                    await worktrees.CreateBranchAsync(r.RepoPath, branch, merged, ct).ConfigureAwait(false);
                    await AppendAsync(r.JobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, merged)).ConfigureAwait(false);
                    return new IntegrationOutcome(IntegrationStatus.Merged, branch, merged, null, []);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new IntegrationOutcome(IntegrationStatus.Cancelled, branch, null, null, []);
            }
        }

        var path = Path.Combine(paths.WorktreesDirectory, $"integ-{JobSuffix(r.JobId)}");
        if (Directory.Exists(path))
            await worktrees.RemoveWorktreeAsync(r.RepoPath, path, CancellationToken.None).ConfigureAwait(false);

        var head = r.BaseCommit;
        try
        {
            await worktrees.CreateBranchWorktreeAsync(r.RepoPath, path, branch, r.BaseCommit, ct).ConfigureAwait(false);
            foreach (var merge in await worktrees.OutermostAsync(r.RepoPath, r.OrderedBranches, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                var conflicts = await worktrees.StartMergeAsync(path, merge, ct).ConfigureAwait(false);
                if (conflicts.Count > 0)
                {
                    // The merge was never committed: removing the worktree drops it and leaves the branch at `head`.
                    await AppendAsync(r.JobId, JobEventTypes.IntegrationConflict, new IntegrationConflict(merge, conflicts)).ConfigureAwait(false);
                    return new IntegrationOutcome(IntegrationStatus.Conflict, branch, head, merge, conflicts);
                }
                head = await worktrees.CommitMergeAsync(path, MergeMessage(merge, branch), ct).ConfigureAwait(false);
            }

            await AppendAsync(r.JobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, head)).ConfigureAwait(false);
            return new IntegrationOutcome(IntegrationStatus.Merged, branch, head, null, []);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new IntegrationOutcome(IntegrationStatus.Cancelled, branch, null, null, []);
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(r.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string MergeMessage(string merged, string into) => $"Merge {merged} into {into}";

    /// <summary>
    /// The head of all the merges made without a worktree, or null when one of them needs it: a conflict (the worktree
    /// merge goes through the merge drivers and reports it) or a git that cannot do it in memory.
    /// </summary>
    private async Task<string?> MergeAllInMemoryAsync(IntegrationRequest r, string branch, CancellationToken ct)
    {
        var head = r.BaseCommit;
        try
        {
            foreach (var merge in r.OrderedBranches)
            {
                ct.ThrowIfCancellationRequested();
                var next = await worktrees.MergeInMemoryAsync(r.RepoPath, head, merge, MergeMessage(merge, branch), ct).ConfigureAwait(false);
                if (next is null)
                    return null;
                head = next;
            }
        }
        catch (GitException)
        {
            return null;
        }
        return head;
    }

    private Task AppendAsync<T>(string jobId, string type, T payload) =>
        store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);
}
