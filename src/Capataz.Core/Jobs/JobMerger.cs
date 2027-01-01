using Capataz.Core.Api;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>Merges the integration branch of a finished job when the user asks for it.</summary>
/// <param name="syncer">Verifies the job again when the user's branch advanced meanwhile.</param>
/// <param name="store">Where a done merge is recorded (job.merged); without one it is not recorded.</param>
public sealed class JobMerger(
    JobService jobs,
    WorktreeManager worktrees,
    BranchMerger merger,
    JobBaseSyncer syncer,
    IEventStore store,
    FolderAdoption folders,
    ArtifactExporter exporter,
    ILogger<JobMerger> logger)
{
    /// <param name="source">Who asked for the merge: "ui", "cli", "mcp" or "auto".</param>
    public async Task<MergeResponse> MergeAsync(string jobId, CancellationToken ct, string source = "ui")
    {
        using var command = await jobs.CommandAsync(jobId, ct).ConfigureAwait(false);
        var state = await jobs.GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new MergeResponse(MergeStatuses.NotFound, null, null, $"No job with id '{jobId}'.");
        if (!state.IsTerminal)
            return new MergeResponse(MergeStatuses.NotFinished, null, null, $"Job '{jobId}' is still running.");

        var repo = state.RepoPath;
        if (state.IntegrationBranch is not { } branch
            || !await worktrees.BranchExistsAsync(repo, branch, ct).ConfigureAwait(false))
            return new MergeResponse(MergeStatuses.NoIntegration, state.IntegrationBranch, null, $"Job '{jobId}' has no integration branch.");

        if (syncer.IsSyncing(jobId))
            return Verifying(branch);

        // What was changed in a folder without git meanwhile is committed first, so the merge does not find it dirty.
        if (FolderAdoption.IsAdopted(repo))
            await folders.SnapshotAsync(repo, ct).ConfigureAwait(false);

        var keepIgnored = JobKinds.CommitsOutputs(state.Kind);
        // Work that failed has no verification to redo, and in an adopted folder the new commits are Capataz's own snapshots.
        var verifiedBase = state.Status == JobStatus.Completed && !FolderAdoption.IsAdopted(repo) ? state.BaseCommit : null;
        var result = await merger.MergeAsync(repo, branch, jobId, ct, keepIgnored: keepIgnored, verifiedBase: verifiedBase).ConfigureAwait(false);
        if (result.Status == MergeStatuses.Outdated
            && (await syncer.StartAsync(jobId, ct).ConfigureAwait(false)).Status is JobBaseSyncStartStatus.Started or JobBaseSyncStartStatus.AlreadySyncing)
            return Verifying(branch);
        if (result.Status != MergeStatuses.Merged)
            return result;
        // Asked twice (two devices), it was merged once: one record, and the postMerge hook runs once.
        if (!await IsRecordedAsync(jobId, result.Commit, ct).ConfigureAwait(false))
            await store.AppendAsync(jobId, JobEventTypes.JobMerged, new JobMerged(result.Commit, source, keepIgnored ? result.Message : null),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        try
        {
            await exporter.ExportAsync(jobId, repo, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The merge is done; a failed delivery does not change the answer.
            logger.LogWarning(ex, "Job {JobId}: the final files were not delivered", jobId);
        }
        return result;
    }

    private async Task<bool> IsRecordedAsync(string jobId, string? commit, CancellationToken ct) =>
        commit is not null && (await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .LastOrDefault(e => e.TaskId == jobId && e.Type == JobEventTypes.JobMerged)?.GetPayload<JobMerged>().Commit == commit;

    private static MergeResponse Verifying(string branch) => new(MergeStatuses.Outdated, branch, null,
        "The repository has commits this job was not verified with. It is being verified with them now: merge again when that ends. Nothing was changed.");
}
