using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public static class SyncStatuses
{
    public const string Ok = "ok";
    public const string AlreadyUpToDate = "already_up_to_date";
    public const string NotFound = "not_found";
    public const string NotSyncable = "not_syncable";
    public const string Failed = "failed";
}

public sealed record JobBaseSyncResult(
    string Status,
    string? BaseCommit,
    string? IntegrationCommit,
    bool Repaired,
    string? Reason = null);

/// <summary>
/// Mini-refinery: merges the repository's current HEAD into a completed job's integration branch,
/// re-verifies tests, and delegates conflicts or test failures to <see cref="IRepairEngine"/>.
/// </summary>
public sealed class JobBaseSyncer(
    IEventStore store,
    WorktreeManager worktrees,
    JobVerifier verifier,
    IRepairEngine repair,
    DataPaths paths,
    IOptions<CapatazOptions> options)
{
    public async Task<JobBaseSyncResult> SyncAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0 || events[0].Type != JobEventTypes.JobCreated)
            return new JobBaseSyncResult(SyncStatuses.NotFound, null, null, false, $"Job '{jobId}' not found.");

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Status != JobStatus.Completed || state.Question || state.NoChanges || state.IntegrationBranch is not { } branch)
            return new JobBaseSyncResult(SyncStatuses.NotSyncable, state.BaseCommit, state.IntegrationCommit, false,
                "Only completed jobs with an integration branch can be synced with base.");

        if (!await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
            return new JobBaseSyncResult(SyncStatuses.NotSyncable, state.BaseCommit, state.IntegrationCommit, false,
                $"Integration branch '{branch}' no longer exists.");

        var head = await worktrees.ResolveCommitAsync(state.RepoPath, "HEAD", ct).ConfigureAwait(false);
        if (head is null)
            return new JobBaseSyncResult(SyncStatuses.NotSyncable, state.BaseCommit, state.IntegrationCommit, false,
                "Could not resolve HEAD in repository.");

        if (string.Equals(head, state.BaseCommit, StringComparison.OrdinalIgnoreCase)
            || await worktrees.IsAncestorAsync(state.RepoPath, head, branch, ct).ConfigureAwait(false))
        {
            return new JobBaseSyncResult(SyncStatuses.AlreadyUpToDate, head, state.IntegrationCommit, false,
                "Integration branch is already up to date with HEAD.");
        }

        IReadOnlyList<string> conflicts;
        string? mergedCommit = null;
        var worktree = paths.TaskWorktree("sync-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            await worktrees.CreateWorktreeOnBranchAsync(state.RepoPath, worktree, branch, ct).ConfigureAwait(false);
            conflicts = await worktrees.StartMergeAsync(worktree, head, ct).ConfigureAwait(false);
            if (conflicts.Count == 0)
            {
                var shortHead = head[..Math.Min(7, head.Length)];
                mergedCommit = await worktrees.CommitMergeAsync(worktree, $"capataz: sync base {shortHead}", ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(state.RepoPath, worktree, CancellationToken.None).ConfigureAwait(false);
        }

        var scope = new EventScope(jobId, null);
        if (conflicts.Count > 0)
        {
            var repaired = await repair.RepairAsync(
                new RepairRequest(
                    jobId, null, RepairKind.IntegrationConflict, state.RepoPath, branch, state.Prompt,
                    WorkerForRepair(state), state.TestCommand ?? "", [], [], conflicts, head),
                null, ct).ConfigureAwait(false);

            if (!repaired.Succeeded || repaired.Commit is null)
                return new JobBaseSyncResult(SyncStatuses.Failed, state.BaseCommit, state.IntegrationCommit, false,
                    repaired.Reason ?? "Failed to resolve merge conflicts with HEAD.");

            await store.AppendAsync(jobId, JobEventTypes.JobSynced,
                new JobSynced("HEAD", head, repaired.Commit, true, !string.IsNullOrWhiteSpace(state.TestCommand), "conflict_resolved"),
                scope, CancellationToken.None).ConfigureAwait(false);
            return new JobBaseSyncResult(SyncStatuses.Ok, head, repaired.Commit, true, "Synced with base after resolving conflicts.");
        }

        var finalCommit = mergedCommit!;
        var wasRepaired = false;
        if (!string.IsNullOrWhiteSpace(state.TestCommand))
        {
            var check = await verifier.VerifyAsync(jobId, state.RepoPath, finalCommit, state.TestCommand, ct).ConfigureAwait(false);
            if (!check.Passed)
            {
                var repaired = await repair.RepairAsync(
                    new RepairRequest(
                        jobId, null, RepairKind.IntegrationTest, state.RepoPath, branch, state.Prompt,
                        WorkerForRepair(state), state.TestCommand, [], check.OutputTail, [], null),
                    null, ct).ConfigureAwait(false);
                if (!repaired.Succeeded || repaired.Commit is null)
                    return new JobBaseSyncResult(SyncStatuses.Failed, state.BaseCommit, state.IntegrationCommit, false,
                        repaired.Reason ?? "Tests failed after syncing with HEAD.");
                finalCommit = repaired.Commit;
                wasRepaired = true;
            }
        }

        await store.AppendAsync(jobId, JobEventTypes.JobSynced,
            new JobSynced("HEAD", head, finalCommit, wasRepaired, !string.IsNullOrWhiteSpace(state.TestCommand),
                wasRepaired ? "test_repaired" : "clean"),
            scope, CancellationToken.None).ConfigureAwait(false);
        return new JobBaseSyncResult(SyncStatuses.Ok, head, finalCommit, wasRepaired,
            wasRepaired ? "Synced with base after repairing tests." : "Synced cleanly with base.");
    }

    private string WorkerForRepair(JobState state) =>
        !string.IsNullOrWhiteSpace(options.Value.Repair.Rung1Worker) ? options.Value.Repair.Rung1Worker!
        : state.Decision?.Worker is { Length: > 0 } w ? w
        : state.Subtasks.Select(s => s.Worker).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
        ?? state.AllowedWorkers.FirstOrDefault()
        ?? "dsh";
}
