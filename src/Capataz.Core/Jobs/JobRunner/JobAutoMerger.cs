using Capataz.Core.Api;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>Merges the branch of a finished job when its project asks for it.</summary>
internal sealed class JobAutoMerger(
    JobEventLog eventLog, IEventStore store, BranchMerger? merger, ProjectStore? projects, ArtifactExporter exporter, ILogger logger)
{
    /// <summary>
    /// For a project that turned it on, merges the branch of a job that was tested and finished everything it was asked;
    /// anything else is left for the user, with the reason recorded. A failed merge never fails the job. Only the
    /// <paramref name="completed"/> subtasks count (a race's losers are not part of the delivery).
    /// </summary>
    /// <param name="commit">The commit being delivered, the tip of <paramref name="branch"/>.</param>
    internal async Task AutoMergeAsync(
        string jobId, JobCreated job, string branch, string commit, IReadOnlyList<string> completed, string? held, CancellationToken ct)
    {
        // A run of a paired set is a measurement: its branch is never merged on its own.
        if (merger is null || projects is null || job.Paired is not null)
            return;

        JobAutoMerged outcome;
        try
        {
            if (!await projects.GetAutoMergeAsync(job.RepoPath, ct).ConfigureAwait(false))
                return;

            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
            var subtasks = state.Subtasks
                .Where(s => completed.Contains(s.Id))
                .ToList();
            held = string.IsNullOrWhiteSpace(job.TestCommand) ? "nothing was tested"
                // Asked for by text of GitHub (an issue, a comment, a log): a person looks at it first.
                : job.Origin?.Client == PrWatcher.Source ? "the GitHub loop started this job"
                // An approval by the visual critic alone, or no visual review at all, is not a verification.
                : state.Visual?.Unverified == true ? "the visuals were not verified"
                : state.Kind == JobKinds.General && state.TextReview?.Verifies(commit) != true ? "the text was not verified"
                : subtasks.Any(s => s.Partial is not null) || state.LeftByRepair is not null ? "the delivery is partial"
                : subtasks.Any(s => s.Warning == WorkerFailures.StepLimitWarning) ? "a worker hit the step limit"
                : held;
            if (held is not null)
                outcome = new JobAutoMerged(MergeStatuses.Skipped, branch, null, $"Not merged: {held}.");
            else
            {
                var merge = await merger.MergeAsync(job.RepoPath, branch, jobId, ct, job.BaseCommit,
                    keepIgnored: JobKinds.CommitsOutputs(job.Kind)).ConfigureAwait(false);
                outcome = new JobAutoMerged(merge.Status, branch, merge.Commit, merge.Message);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the automatic merge failed", jobId);
            outcome = new JobAutoMerged(MergeStatuses.Skipped, branch, null, $"Not merged: {ex.Message}");
        }
        await eventLog.AppendAsync(jobId, JobEventTypes.JobAutoMerge, outcome).ConfigureAwait(false);
        if (outcome.Status != MergeStatuses.Merged)
            return;
        try
        {
            await exporter.ExportAsync(jobId, job.RepoPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the final files were not delivered", jobId);
        }
    }
}
