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

/// <summary>Runs again a job that was cancelled or failed.</summary>
internal sealed class JobResumer(IEventStore store, WorktreeManager worktrees, JobRunnerHost host)
{
    /// <summary>
    /// A job that can run again: cancelled, or failed for any reason except going over its budget or having been
    /// replaced by the job it escalated to.
    /// </summary>
    private static bool IsResumable(JobState state) =>
        state.Status == JobStatus.Cancelled
        || (state.Status == JobStatus.Failed
            && state.EscalatedTo is null
            && state.FailureKind != JobScheduler.BudgetExceeded);

    /// <summary>
    /// Runs again, in the same job, a job that was cancelled or failed (see <see cref="IsResumable"/>): the saved
    /// plan is reused (with the workers swapped when it was approved) and subtasks whose branch still holds their commit
    /// are kept. Anything else starts over; its leftover branches are deleted first.
    /// </summary>
    internal async Task<JobResumeResult> ResumeAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!JobQueries.IsJobStream(events))
            return new JobResumeResult(JobResumeStatus.NotFound, []);
        if (host.IsRunning(jobId))
            return new JobResumeResult(JobResumeStatus.AlreadyRunning, []);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (!IsResumable(state))
            return new JobResumeResult(JobResumeStatus.NotResumable, [],
                "Only a job that was cancelled or failed, without going over its budget or being replanned, can be resumed.");
        if (JobQueries.CreatedEvent(events) is not { } createdEvent)
            return new JobResumeResult(JobResumeStatus.NotResumable, [],
                "The job ended while it was being prepared; create it again.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobResumeResult(JobResumeStatus.NotResumable, [], $"'{state.RepoPath}' is no longer a git repository.");

        var kept = new List<string>();
        foreach (var s in state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded))
        {
            var tip = await worktrees.ResolveCommitAsync(state.RepoPath, $"refs/heads/{JobScheduler.BranchName(jobId, s.Id)}", ct)
                .ConfigureAwait(false);
            if (tip is not null && (s.Commit is null || string.Equals(tip, s.Commit, StringComparison.OrdinalIgnoreCase)))
                kept.Add(s.Id);
        }

        // A crash between the commit and the projection leaves the commit on the branch with its trailer and the task
        // verified, but the subtask not marked as succeeded: the work is done and is not redone.
        foreach (var s in state.Subtasks.Where(s => s.Status != SubtaskStatus.Succeeded && s.TaskId is not null))
        {
            if (await IsCommittedAndVerifiedAsync(jobId, state.RepoPath, s, ct).ConfigureAwait(false))
                kept.Add(s.Id);
        }

        // Leftovers of what did not finish: a partial subtask branch or a half-built integration branch.
        var leftovers = (state.Plan?.Subtasks ?? []).Where(s => !kept.Contains(s.Id))
            .Select(s => JobScheduler.BranchName(jobId, s.Id))
            .Append(JobIntegrator.BranchName(jobId));
        foreach (var branch in leftovers)
        {
            if (await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
        }

        // The workers chosen when the plan was approved still apply to what runs again.
        var swaps = events.LastOrDefault(e => e.Type == JobEventTypes.PlanApproved)?.GetPayload<PlanApproved>().Workers;
        var plan = state.Plan is null || swaps is not { Count: > 0 } ? state.Plan : JobPlanExecutor.WithWorkers(state.Plan, swaps);

        var created = createdEvent.GetPayload<JobCreated>() with { PlanOnly = state.PlanOnly };
        await store.AppendAsync(jobId, JobEventTypes.JobResumed, new JobResumed(kept),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        host.Start(jobId, created, new JobResume(plan, kept));
        return new JobResumeResult(JobResumeStatus.Resumed, kept);
    }

    private async Task<bool> IsCommittedAndVerifiedAsync(string jobId, string repo, SubtaskState s, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{JobScheduler.BranchName(jobId, s.Id)}", ct)
            .ConfigureAwait(false);
        if (tip is null)
            return false;

        var message = await new GitClient().RunAsync(repo, ["log", "-1", "--format=%B", tip], ct).ConfigureAwait(false);
        if (!message.Success)
            return false;
        var (taskTrailer, subtaskTrailer) = CommitTrailers.Parse(message.StdOut);
        if (!string.Equals(subtaskTrailer, s.Id, StringComparison.Ordinal)
            || !string.Equals(taskTrailer, s.TaskId, StringComparison.Ordinal))
            return false;

        var taskEvents = await store.ReadAsync(s.TaskId!, 0, ct).ConfigureAwait(false);
        return taskEvents.Any(e => e.Type == EventTypes.TaskCompleted && e.GetPayload<TaskCompleted>().Approved);
    }

}
