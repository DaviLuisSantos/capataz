using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Reads, reviews and discards jobs: the queries of the /jobs API.</summary>
internal sealed class JobQueries(IEventStore store, WorktreeManager worktrees)
{
    public async Task<JobState?> GetAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        // Only a stream that is itself a job starts with job.created (or job.accepted, while it is prepared); task
        // streams of the same id do not exist.
        return IsJobStream(events) ? JobProjection.Fold(events, DateTimeOffset.UtcNow) : null;
    }

    internal static bool IsJobStream(IReadOnlyList<TaskEvent> events) =>
        events.Count > 0 && events[0].Type is JobEventTypes.JobCreated or JobEventTypes.JobAccepted;

    /// <summary>The job.created of the stream; null while the job is still being prepared (or its preparation failed).</summary>
    internal static TaskEvent? CreatedEvent(IReadOnlyList<TaskEvent> events) =>
        events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated);

    /// <summary>Unified diff from the job's base commit to its integration branch.</summary>
    public async Task<JobDiff> DiffAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiff(JobDiffStatus.NotFound, null);
        if (!state.IsTerminal)
            return new JobDiff(JobDiffStatus.NotFinished, null);
        if (state.IntegrationBranch is not { } branch
            || !await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
            return new JobDiff(JobDiffStatus.NoIntegration, null);
        return new JobDiff(JobDiffStatus.Ok, await worktrees.DiffAsync(state.RepoPath, state.BaseCommit, branch, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Records a person's verdict on a job Capataz approved (job.reviewed): only a completed job that ran its subtasks
    /// (not a plan, not a question) can be reviewed. The latest review counts.
    /// </summary>
    public async Task<JobReviewStatus> ReviewAsync(string jobId, string? verdict, string? note, CancellationToken ct = default)
    {
        if (ReviewVerdicts.Parse(verdict) is not { } parsed)
            return JobReviewStatus.InvalidVerdict;
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return JobReviewStatus.NotFound;
        if (state.Status != JobStatus.Completed || state.PlanOnly || state.Question)
            return JobReviewStatus.NotApproved;
        await store.AppendAsync(jobId, JobEventTypes.JobReviewed,
            new JobReviewed(parsed, string.IsNullOrWhiteSpace(note) ? null : note.Trim()),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return JobReviewStatus.Ok;
    }

    /// <summary>
    /// Deletes the integration branch and the subtask branches of a finished job and records it (job.discarded). Never
    /// touches the user's branch.
    /// </summary>
    public async Task<JobDiscardResult> DiscardAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiscardResult(JobDiscardStatus.NotFound, []);
        if (!state.IsTerminal)
            return new JobDiscardResult(JobDiscardStatus.NotFinished, []);

        // The lane of a job the server left halfway is still there.
        var branches = new List<string> { MergeLane.BranchName(jobId) };
        if (state.IntegrationBranch is { } integration)
            branches.Add(integration);
        foreach (var s in state.Subtasks)
        {
            var name = JobScheduler.BranchName(jobId, s.Id);
            if (!branches.Contains(name))
                branches.Add(name);
        }

        var deleted = new List<string>();
        foreach (var branch in branches)
        {
            if (!await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                continue;
            await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
            deleted.Add(branch);
        }
        await store.AppendAsync(jobId, JobEventTypes.JobDiscarded, new JobDiscarded(deleted),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return new JobDiscardResult(JobDiscardStatus.Ok, deleted);
    }
}
