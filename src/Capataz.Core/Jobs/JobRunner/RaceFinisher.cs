using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Workers;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Picks the winner of a race and hands it to the <see cref="JobFinisher"/>.</summary>
internal sealed class RaceFinisher(
    JobEventLog eventLog, JobFinisher finisher, JobVerifier verifier, WorktreeManager worktrees, IEventStore store,
    IOptions<CapatazOptions> options, IDiffCritic critic, IRaceTieJudge tieJudge, DataPaths paths, ILogger logger)
{
    /// <summary>
    /// Ends a race. When the contestants that finished changed nothing, the job ends as one that changed nothing.
    /// Otherwise the arbiter picks the winner, which alone is integrated, reusing the review the critic made of it.
    /// Without a winner the job fails without escalating and the branches stay for inspection.
    /// </summary>
    internal async Task FinishRaceAsync(
        string jobId, JobCreated job, Plan plan, ScheduleResult result, string? context, CancellationToken ct, CancellationToken shutdown)
    {
        if (result.Completed.Count > 0 && job.TestBase is null && await eventLog.ChangedNothingAsync(jobId, result.Completed).ConfigureAwait(false))
        {
            await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, result.Completed, result.Branches)).ConfigureAwait(false);
            return;
        }

        var originalPrompt = JobPrompts.WithConversation(JobPrompts.ForWorkers(job).Prompt, context);
        var arbiter = new RaceArbiter(
            verifier, worktrees, store, options, critic, logger,
            tieJudge, new ReproChecker(worktrees, verifier, paths, logger), Random.Shared);
        var outcome = await arbiter.JudgeAsync(jobId, job, plan, result, originalPrompt, ct).ConfigureAwait(false);
        if (job.Duel && DuelPlanner.Result(outcome.Finished) is { } duel)
            await eventLog.AppendAsync(jobId, JobEventTypes.DuelRecorded, duel).ConfigureAwait(false);
        if (outcome.WinnerId is not { } winnerId)
        {
            var summary = string.Join("; ", outcome.Finished.Entries.Select(e =>
                e.Detail is null ? $"{e.SubtaskId} ({e.Worker}): {e.Status}" : $"{e.SubtaskId} ({e.Worker}): {e.Status}, {e.Detail}"));
            var reason = $"race: nenhum competidor passou: {summary}";
            await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed,
                new JobFailed(reason, result.Completed, RaceStatuses.NoWinner, null, FailureCategoryClassifier.Classify(reason), Detail: reason)).ConfigureAwait(false);
            return;
        }

        var winner = plan.Subtasks.First(s => s.Id == winnerId);
        var won = new ScheduleResult(true, false, [winnerId], [JobScheduler.BranchName(jobId, winnerId)], null);
        var verified = outcome is { WinnerVerification: { } v, WinnerCommit: { Length: > 0 } c } ? new VerifiedCommit(c, v) : null;
        await finisher.IntegrateAndFinishAsync(
            jobId, job, plan with { Subtasks = [winner] }, won, context, ct, shutdown, outcome.WinnerReview, verified).ConfigureAwait(false);
    }
}
