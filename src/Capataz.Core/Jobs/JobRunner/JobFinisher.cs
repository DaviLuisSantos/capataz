using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Turns the completed subtasks of a job into its integrated, verified, checked and reviewed branch.</summary>
internal sealed class JobFinisher(
    JobEventLog eventLog, IntegrationMerger merger, IntegrationVerifier verifier, IntegrationReviewer reviewer, JobAutoMerger autoMerger,
    CheckStep checks, VisualStep visual, TextReviewStep text, FinalRender finalRender, JobEnder ender)
{
    /// <summary>
    /// Merges the completed subtask branches, repairs conflicts, verifies the result with the job's test command (repairing
    /// once), runs the stages of the job's kind (before the review, and the final ones after it), looks at what those
    /// before the review rendered (and at what a repair of the review left) or reads the text they checked, re-reviews when the final render repaired the commit,
    /// and writes the terminal event. Branches are never deleted.
    /// </summary>
    /// <param name="priorReview">A review the critic already made of the same diff (a race winner's); it is reused.</param>
    /// <param name="priorVerification">
    /// A run of the test command already made (a race winner's); reused when the integration commit is that same commit.
    /// </param>
    internal async Task IntegrateAndFinishAsync(
        string jobId, JobCreated job, Plan plan, ScheduleResult result, string? context, CancellationToken ct, CancellationToken shutdown,
        CriticReview? priorReview = null, VerifiedCommit? priorVerification = null)
    {
        var defaultWorker = plan.Subtasks.FirstOrDefault(s => result.Completed.Contains(s.Id))?.Worker ?? job.AllowedWorkers.FirstOrDefault() ?? "";
        var missing = plan.Subtasks.Where(s => result.Missing?.Contains(s.Id) == true).ToList();
        var delivery = new JobDelivery(
            jobId, job, result.Completed, JobPrompts.WithConversation(JobPrompts.ForWorkers(job).Prompt, context) + LeftOut(missing), defaultWorker,
            result.Integrated);

        if (await merger.MergeAsync(delivery, plan, ct, shutdown).ConfigureAwait(false) is not { } integrated)
            return;

        var branch = integrated.Branch;
        // The critic and the repro check start with the verification; what they say counts only if this commit is accepted.
        var speculative = reviewer.StartSpeculative(delivery, integrated, priorReview, ct);
        ReviewedCommit? reviewed;
        try
        {
            if (await verifier.VerifyAsync(
                    delivery, integrated, priorVerification, ct, shutdown, speculative is null ? null : speculative.DiscardAsync)
                    .ConfigureAwait(false) is not { } commit)
                return;
            var checkedCommit = await checks.RunAsync(delivery, branch, commit, ct).ConfigureAwait(false);
            // A rejected or cancelled result passes through untouched, so all of them end the job the same way.
            var seen = await visual.RunAsync(delivery, branch, checkedCommit, ct).ConfigureAwait(false);
            seen = await text.RunAsync(delivery, branch, seen, ct).ConfigureAwait(false);
            if (seen.Commit is not { } accepted)
            {
                if (speculative is not null)
                    await speculative.DiscardAsync().ConfigureAwait(false);
                await EndAsync(delivery, seen, shutdown).ConfigureAwait(false);
                return;
            }
            reviewed = await reviewer.ReviewAsync(delivery, branch, accepted, priorReview, ct, shutdown, speculative, seen.Stages).ConfigureAwait(false);
        }
        finally
        {
            // Also when something above throws: the caller then writes the terminal event, and nothing may be written after it.
            if (speculative is not null)
                await speculative.DiscardAsync().ConfigureAwait(false);
        }
        if (reviewed is null)
            return;

        // The critic reads code and its repair may move what is on screen: that is looked at too, before the final render.
        if (reviewed.Rechecked is { } rechecked)
        {
            var looked = await visual.RunAsync(delivery, branch, rechecked, ct).ConfigureAwait(false);
            if (looked.Commit is not { } final)
            {
                await EndAsync(delivery, looked, shutdown).ConfigureAwait(false);
                return;
            }
            if (!string.Equals(final, reviewed.Commit, StringComparison.OrdinalIgnoreCase))
                reviewed = new ReviewedCommit(final, reviewed.Held ?? "the visual review changed what the review had approved");
        }

        var rendered = await finalRender.RunAsync(delivery, branch, reviewed.Commit, ct).ConfigureAwait(false);
        if (rendered.Commit is not { } delivered)
        {
            await EndAsync(delivery, rendered, shutdown).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(delivered, reviewed.Commit, StringComparison.OrdinalIgnoreCase))
        {
            reviewed = await reviewer.ReviewAsync(delivery, branch, delivered, null, ct, shutdown, null).ConfigureAwait(false);
            if (reviewed is null)
                return;
            delivered = reviewed.Commit;
        }

        await autoMerger.AutoMergeAsync(jobId, job, branch, delivered, result.Completed,
            missing.Count > 0 ? "the delivery is partial" : reviewed.Held, ct).ConfigureAwait(false);

        await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted,
            new JobCompleted(false, result.Completed, result.Branches, branch, delivered,
                Missing: missing.Count > 0 ? [.. missing.Select(s => s.Id)] : null)).ConfigureAwait(false);
    }

    /// <summary>Keeps the critic from asking for what failed and the repairs from writing it: a resume does that.</summary>
    private static string LeftOut(IReadOnlyList<Subtask> missing) => missing.Count == 0 ? "" :
        "\n\n## Not in this delivery\nThese parts of the request failed and will be done later. Do not write them and do not report them as missing:\n"
            + string.Join("\n", missing.Select(s => $"- {s.Title}"));

    /// <summary>The terminal event of a job whose stages did not accept the commit.</summary>
    private Task EndAsync(JobDelivery delivery, CheckStepResult step, CancellationToken shutdown) => step.Cancelled
        ? ender.AppendCancelledAsync(delivery.JobId, delivery.Job.RepoPath, delivery.Completed, shutdown)
        : ender.FailNeedsHumanAsync(delivery.JobId, delivery.Job, delivery.Completed, step.FailureDetail!, step.LastOutput, step.Cause, step.RepairReason);
}
