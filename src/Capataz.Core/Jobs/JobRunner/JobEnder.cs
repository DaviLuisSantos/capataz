using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Ends a job that did not complete: cancelled, stopped by the shutdown, escalated or handed to a human.</summary>
internal sealed class JobEnder(
    JobEventLog eventLog, WorktreeManager worktrees, IOptions<CapatazOptions> options, IJobEscalator escalator, ILogger logger)
{
    private const int EscalationOutputLines = 30;

    /// <summary>
    /// A job the user cancelled leaves no integration branch behind (a cancelled job may never be resumed); the completed
    /// subtask branches stay for a resume. A job stopped by the shutdown keeps it: the resume deletes it.
    /// </summary>
    internal async Task AppendCancelledAsync(string jobId, string repo, IReadOnlyList<string> completed, CancellationToken shutdown)
    {
        if (shutdown.IsCancellationRequested)
        {
            await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(JobRunner.ShutdownReason, completed, null, null, FailureCategoryClassifier.Classify(JobRunner.ShutdownReason))).ConfigureAwait(false);
            return;
        }

        await DeleteIntegrationBranchAsync(jobId, repo).ConfigureAwait(false);
        var quota = Budget.FreeCallScope.Current?.PauseReason;
        await eventLog.AppendAsync(jobId, JobEventTypes.JobCancelled,
            new JobCancelled(quota ?? JobRunner.CancelledReason, completed, Paused: quota is not null)).ConfigureAwait(false);
    }

    /// <summary>A failed cleanup is logged and does not change the job's result.</summary>
    private async Task DeleteIntegrationBranchAsync(string jobId, string repo)
    {
        var branch = JobIntegrator.BranchName(jobId);
        try
        {
            if (await worktrees.BranchExistsAsync(repo, branch, CancellationToken.None).ConfigureAwait(false))
                await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch}", jobId, branch);
        }
    }

    /// <param name="cause">What the user must fix first (see <see cref="RepairOutcome.Cause"/>): it takes the place of the generic reason.</param>
    /// <param name="repairReason">Why the repair stopped (<see cref="RepairOutcome.LastReason"/>): added to the event's detail only.</param>
    internal async Task FailNeedsHumanAsync(
        string jobId, JobCreated job, IReadOnlyList<string> completed, string detail, IReadOnlyList<string> lastOutput,
        string? cause = null, string? repairReason = null)
    {
        var full = string.IsNullOrWhiteSpace(repairReason) ? detail : $"{detail}\nrepair: {repairReason}";
        logger.LogWarning("Job {JobId} needs a human: {Detail}", jobId, full);
        await EscalateAsync(jobId, job, detail, lastOutput).ConfigureAwait(false);
        await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(cause ?? JobRunner.NeedsHuman, completed, JobRunner.NeedsHuman, lastOutput, FailureCategoryClassifier.Classify(cause ?? detail), Detail: full)).ConfigureAwait(false);
    }

    /// <summary>
    /// The integration failed at the dependency install and the base commit fails the same way: nothing in the diff to
    /// repair, and a replanned job would hit the same wall, so there is no escalation. The integration branch stays.
    /// </summary>
    internal async Task FailBaseBrokenAsync(string jobId, IReadOnlyList<string> completed, IReadOnlyList<string> lastOutput)
    {
        logger.LogWarning("Job {JobId}: the base commit already fails the dependency install; no repair", jobId);
        await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed,
            new JobFailed(JobRunner.BaseInstallFailed, completed, JobRunner.NeedsHuman, lastOutput, FailureCategory.Other)).ConfigureAwait(false);
    }

    /// <summary>
    /// The integration failed tests that the base commit fails too: nothing in the diff to repair, and no escalation, as in
    /// <see cref="FailBaseBrokenAsync"/>. The integration branch stays.
    /// </summary>
    internal async Task FailBaseTestsAsync(string jobId, IReadOnlyList<string> completed, IReadOnlyList<string> lastOutput)
    {
        logger.LogWarning("Job {JobId}: the same tests already fail at the base commit; no repair", jobId);
        await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed,
            new JobFailed(JobRunner.BaseTestsFail, completed, JobRunner.NeedsHuman, lastOutput, FailureCategory.Other)).ConfigureAwait(false);
    }

    /// <summary>
    /// A job that skipped the plan and failed gets one planned retry as a new job. The job.escalated event is written
    /// before the terminal job.failed, so whoever reads the finished job already sees where it went.
    /// </summary>
    internal async Task EscalateAsync(string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput)
    {
        if (escalator is null || job.Question || !job.SkipPlan || !job.EscalateOnFailure || !options.Value.Lead.EscalateSkipPlanFailures)
            return;

        try
        {
            var newJobId = await escalator.EscalateAsync(
                jobId, job, reason, [.. lastOutput.TakeLast(EscalationOutputLines)], CancellationToken.None).ConfigureAwait(false);
            if (newJobId is not null)
                await eventLog.AppendAsync(jobId, JobEventTypes.JobEscalated, new JobEscalated(newJobId, reason)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} could not be escalated", jobId);
        }
    }
}
