using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Stats;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs again a job that was cancelled or failed.</summary>
/// <param name="prepareAgain">Starts over the preparation of an accepted job, given its events.</param>
internal sealed class JobResumer(
    IEventStore store, WorktreeManager worktrees, JobRunnerHost host,
    Func<string, IReadOnlyList<TaskEvent>, CancellationToken, Task<JobResumeResult>> prepareAgain, CapatazOptions? settings = null, TimeProvider? clock = null)
{
    /// <summary>
    /// A job that can run again: cancelled, failed for any reason except going over its budget or having been
    /// replaced by the job it escalated to, or completed without a part of its plan, until its branch is merged or discarded.
    /// </summary>
    private static bool IsResumable(JobState state) =>
        state.Status == JobStatus.Cancelled
        || state is { Status: JobStatus.Completed, Missing.Count: > 0, Merged: false, Discarded: false }
        || (state.Status == JobStatus.Failed
            && state.EscalatedTo is null
            && state.FailureKind != JobScheduler.BudgetExceeded);

    /// <summary>
    /// Runs again, in the same job, a job that was cancelled, failed or delivered in part (see <see cref="IsResumable"/>): the saved
    /// plan is reused (with the workers swapped when it was approved) and subtasks whose branch still holds their commit
    /// are kept. One whose branch holds the partial work of a worker that failed continues from there. Anything else starts
    /// over; its leftover branches are deleted first. A job the server interrupted, or a person paused, while preparing it is
    /// prepared again, and so is one that did not start because a job it waited for failed: it waits again.
    /// </summary>
    internal async Task<JobResumeResult> ResumeAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!JobQueries.IsJobStream(events))
            return new JobResumeResult(JobResumeStatus.NotFound, []);
        if (host.IsRunning(jobId))
            return new JobResumeResult(JobResumeStatus.AlreadyRunning, []);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Paused && settings?.FreeCalls.Enabled == true)
        {
            var root = settings.DataDirectory ?? DataPaths.DefaultRoot();
            var checkpoint = Budget.FreeCallScope.ReadCheckpoint(root, jobId);
            if (checkpoint?.ResumeAt is { } until && until > (clock ?? TimeProvider.System).GetUtcNow())
                return new JobResumeResult(JobResumeStatus.NotResumable, [], $"Free quota paused until {until:O}");
        }
        if (!IsResumable(state))
            return new JobResumeResult(JobResumeStatus.NotResumable, [],
                "Only a job that was cancelled, that failed without going over its budget or being replanned, or that delivered "
                    + "only part of its plan and was not merged nor discarded, can be resumed.");
        if (JobQueries.CreatedEvent(events) is not { } createdEvent)
            return state.Paused || state.FailureKind == JobChain.WaitFailed
                || state.Reason is JobService.PreparingInterruptedReason or CapatazInitializer.InterruptedReason
                ? await prepareAgain(jobId, events, ct).ConfigureAwait(false)
                : new JobResumeResult(JobResumeStatus.NotResumable, [],
                "The job ended while it was being prepared; create it again.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobResumeResult(JobResumeStatus.NotResumable, [], $"'{state.RepoPath}' is no longer a git repository.");

        var kept = new List<string>();
        foreach (var s in state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded))
        {
            var tip = await worktrees.BranchTipAsync(state.RepoPath, JobScheduler.BranchName(jobId, s.Id), ct)
                .ConfigureAwait(false);
            if (tip is not null && (s.Commit is null || string.Equals(tip, s.Commit, StringComparison.OrdinalIgnoreCase)))
                kept.Add(s.Id);
        }

        // A crash between the commit and the projection leaves the commit on the branch with its trailer and the task
        // verified, but the subtask not marked as succeeded: the work is done and is not redone.
        foreach (var s in state.Subtasks.Where(s => s.Status != SubtaskStatus.Succeeded && s.TaskId is not null
            // Started over from what was merged, it does not conflict again.
            && s.Blocked != BlockReasons.Conflict))
        {
            if (await IsCommittedAndVerifiedAsync(jobId, state.RepoPath, s, ct).ConfigureAwait(false))
                kept.Add(s.Id);
        }

        var continues = await PartialWorkAsync(jobId, state, createdEvent.GetPayload<JobCreated>(), kept, events, ct).ConfigureAwait(false);

        // Leftovers of what did not finish: the branch of a subtask that starts over or a half-built integration branch.
        // Without a plan, the subtasks are the ones started early: the next plan may give their ids, and so their branches, again.
        var leftovers = (state.Plan?.Subtasks.Select(s => s.Id) ?? state.Subtasks.Select(s => s.Id))
            .Where(id => !kept.Contains(id) && !continues.ContainsKey(id))
            .Select(id => JobScheduler.BranchName(jobId, id))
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
        if (state.TeamProfile is not null)
            await store.AppendAsync(jobId, JobEventTypes.TeamResumed, new TeamResumed("resume"),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        host.Start(jobId, created, new JobResume(plan, kept, continues));
        return new JobResumeResult(JobResumeStatus.Resumed, kept);
    }

    private async Task<bool> IsCommittedAndVerifiedAsync(string jobId, string repo, SubtaskState s, CancellationToken ct)
    {
        var tip = await worktrees.BranchTipAsync(repo, JobScheduler.BranchName(jobId, s.Id), ct)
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

    /// <summary>
    /// By subtask, the last attempt whose partial work is still on the branch, which goes back to that commit. None for a
    /// contestant of a race, which runs on its own work, nor for a subtask with a dependency that runs again: its commit was
    /// made on top of the old result of that dependency.
    /// </summary>
    private async Task<Dictionary<string, PriorAttempt>> PartialWorkAsync(
        string jobId, JobState state, JobCreated job, IReadOnlyCollection<string> kept, IReadOnlyList<TaskEvent> events, CancellationToken ct)
    {
        var continues = new Dictionary<string, PriorAttempt>();
        if (state.Plan is null || job.Race is > 1)
            return continues;

        var byId = state.Plan.Subtasks.ToDictionary(s => s.Id);
        bool DependenciesKept(Subtask s) => s.DependsOn.All(d => kept.Contains(d) && byId.TryGetValue(d, out var dep) && DependenciesKept(dep));

        foreach (var s in state.Plan.Subtasks.Where(s => !kept.Contains(s.Id) && DependenciesKept(s)))
        {
            var branch = JobScheduler.BranchName(jobId, s.Id);
            var tip = await worktrees.BranchTipAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
            if (tip is null)
                continue;
            for (var i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].Type != JobEventTypes.SubtaskScheduled)
                    continue;
                var attempt = events[i].GetPayload<SubtaskScheduled>();
                if (attempt.SubtaskId != s.Id
                    || TaskProjection.Fold(events.Where(e => e.TaskId == attempt.TaskId)) is not { Changes: { } changes } task
                    || !LeftPartialWork(task))
                    continue;
                // An attempt from before the branch was started over is not in it.
                if (!await worktrees.IsAncestorAsync(state.RepoPath, changes.Commit, tip, ct).ConfigureAwait(false))
                    continue;
                if (!string.Equals(tip, changes.Commit, StringComparison.OrdinalIgnoreCase))
                    await worktrees.MoveBranchAsync(state.RepoPath, branch, changes.Commit, ct).ConfigureAwait(false);
                continues[s.Id] = new PriorAttempt(attempt.Worker, branch, task.Reason ?? "", changes.Files ?? []);
                break;
            }
        }
        return continues;
    }

    /// <summary>Same rule as <see cref="SubtaskOutcome.PartialCommit"/>: what a guard rejected is not work to continue from.</summary>
    private static bool LeftPartialWork(TaskState task) =>
        task.Status == CapatazTaskStatus.Failed && task.Reason is { } reason
        && !reason.StartsWith("contract tamper:", StringComparison.Ordinal)
        && !reason.StartsWith("test tamper:", StringComparison.Ordinal);
}
