using Capataz.Core.Events;
using Capataz.Core.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Starts subtasks while the lead still writes the plan, and keeps or discards them when it is done.</summary>
internal sealed class EarlySubtasks(
    JobEventLog eventLog, JobScheduler scheduler, CitedIssues issues, WorktreeManager worktrees, IOptions<CapatazOptions> options,
    ILogger logger)
{
    /// <summary>Starts a subtask the stream gave and adds it to <paramref name="live"/>.</summary>
    /// <param name="elapsedMs">Time since the start of the planning attempt.</param>
    /// <param name="known">The number of subtasks of the plan known so far.</param>
    internal async Task StartAsync(
        string jobId, JobCreated job, List<EarlySubtask> live, Subtask streamed, int attempt, long elapsedMs, int known,
        string? context, string? memoryBlock, string? sessions, CancellationToken ct)
    {
        try
        {
            var subtask = await issues.WithCitedIssuesAsync(job, streamed, ct).ConfigureAwait(false);
            await eventLog.AppendAsync(jobId, JobEventTypes.PlanEarlyDispatched, new EarlySubtaskDispatched(attempt, streamed, elapsedMs))
                .ConfigureAwait(false);
            live.Add(await scheduler.StartEarly(
                jobId, subtask, streamed, job, options.Value.SubtaskTimeoutSeconds, attempt, elapsedMs, known, ct,
                context, memoryBlock, sessions));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The subtask then starts with the final plan, as without streaming.
            logger.LogWarning(ex, "Job {JobId}: could not start subtask {Subtask} early", jobId, streamed.Id);
        }
    }

    /// <summary>The early subtasks the valid plan keeps; the others are discarded. Empties <paramref name="live"/>.</summary>
    internal async Task<List<EarlySubtask>> KeepAsync(string jobId, string repo, List<EarlySubtask> live, Plan valid)
    {
        var kept = new List<EarlySubtask>();
        foreach (var started in live)
        {
            if (EarlyDiscardReasons.Verdict(started.Subtask, valid) is { } why)
                await DiscardAsync(jobId, repo, [started], why).ConfigureAwait(false);
            else
                kept.Add(started);
        }
        live.Clear();
        return kept;
    }

    /// <summary>
    /// Stops subtasks started early, deletes their branches and writes plan.early_discarded for each; empties the list.
    /// A branch that cannot be deleted is only logged.
    /// </summary>
    internal async Task DiscardAsync(string jobId, string repo, List<EarlySubtask> started, string reason)
    {
        foreach (var handle in started)
        {
            await handle.StopAsync().ConfigureAwait(false);
            var branch = JobScheduler.BranchName(jobId, handle.Subtask.Id);
            // The branch must be gone before the final plan's run of the same subtask creates it again. Another git command
            // on the repository (the other subtasks, the cancelled task's own cleanup) can hold a ref lock for a moment, and
            // `git branch -D` then fails without throwing: a few tries are made.
            for (var tries = 1; ; tries++)
            {
                try
                {
                    await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
                    if (!await worktrees.BranchExistsAsync(repo, branch, CancellationToken.None).ConfigureAwait(false))
                        break;
                }
                catch (Exception ex) when (tries < 5)
                {
                    logger.LogDebug(ex, "Job {JobId}: deleting the branch {Branch} failed; trying again", jobId, branch);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch} of an early subtask", jobId, branch);
                    break;
                }
                if (tries >= 5)
                {
                    logger.LogWarning("Job {JobId} could not delete the branch {Branch} of an early subtask", jobId, branch);
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200 * tries)).ConfigureAwait(false);
            }
            await eventLog.AppendAsync(jobId, JobEventTypes.PlanEarlyDiscarded, new EarlySubtaskDiscarded(handle.Attempt, handle.Subtask.Id, reason))
                .ConfigureAwait(false);
        }
        started.Clear();
    }
}
