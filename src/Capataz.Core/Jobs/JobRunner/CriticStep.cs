using System.Diagnostics;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Telemetry;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>The critic's review of an integrated branch, and the repair of what it blocks.</summary>
internal sealed class CriticStep(
    JobEventLog eventLog, IDiffCritic? critic, IWorkerCatalog? catalog, WorktreeManager worktrees, TestProtection protection,
    IntegrationRepair repairs, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>Why a review is missing when the critic did not say.</summary>
    internal const string NoReview = "the critic gave no review";

    /// <summary>Is there a critic to ask?</summary>
    internal bool Enabled => critic is not null;

    /// <summary>
    /// Asks the critic for a review of the branch's diff and writes critic.started and critic.finished. critic.finished is
    /// always written once started: when the critic gives no review or fails, with an empty approval and the reason in
    /// Skipped. Null without a critic.
    /// </summary>
    /// <param name="priorReview">
    /// A review already made of the same diff: it is recorded and acted on without asking the critic again.
    /// </param>
    /// <param name="at">The commit to review instead of the branch's tip, for a review that runs while the branch may still move.</param>
    /// <param name="stages">The stages of the kind that ran on the commit.</param>
    internal async Task<CriticPass?> ReviewAsync(
        JobDelivery delivery, string branch, CancellationToken ct, CriticReview? priorReview = null, string? at = null,
        IReadOnlyList<CheckFinished>? stages = null)
    {
        var (jobId, job, defaultWorker) = (delivery.JobId, delivery.Job, delivery.DefaultWorker);
        if (priorReview is not null)
        {
            await eventLog.AppendAsync(jobId, JobEventTypes.CriticFinished, new CriticFinished(priorReview)).ConfigureAwait(false);
            return new CriticPass(priorReview, null);
        }
        if (critic is null)
            return null;

        var o = options.Value;
        var provider = DiffCritic.ChooseProvider(defaultWorker, o.Critic, w => WorkerFamily.Of(w, catalog, o));
        await eventLog.AppendAsync(jobId, JobEventTypes.CriticStarted, new CriticStarted(provider, o.Critic.Model)).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        CriticReview? review;
        string? skipped;
        string? noReview = null;
        using var span = CapatazTelemetry.StartAgent("critic", jobId, null, provider, o.Critic.Model);
        try
        {
            var revision = at ?? branch;
            var diff = await worktrees.DiffAsync(job.RepoPath, job.GuardBase, revision, ct).ConfigureAwait(false);
            var modifiedTests = await protection.ModifiedTestsAsync(job, revision, ct).ConfigureAwait(false);
            review = await critic.ReviewAsync(
                new CriticRequest(job.RepoPath, delivery.OriginalPrompt, diff, defaultWorker, branch, modifiedTests,
                    OnNoReview: why => noReview = why,
                    PassedChecks: stages is null ? null : [.. stages.Where(s => s.Passed).Select(s => s.Stage)]), ct).ConfigureAwait(false);
            skipped = review is null ? noReview ?? NoReview : null;
            CapatazTelemetry.FinishAgent(span, review?.Tokens, review?.CostUsd, null, skipped);
        }
        catch (Exception ex)
        {
            var cancelled = ct.IsCancellationRequested;
            if (!cancelled)
                logger.LogWarning(ex, "Job {JobId}: the critic could not review the diff", jobId);
            var empty = new CriticReview(true, "", [], provider, watch.ElapsedMilliseconds);
            var reason = cancelled ? "cancelled" : $"the critic failed: {ex.Message}";
            CapatazTelemetry.FinishAgent(span, null, null, null, reason);
            await eventLog.AppendAsync(jobId, JobEventTypes.CriticFinished, new CriticFinished(empty, reason)).ConfigureAwait(false);
            if (cancelled)
                throw;
            return new CriticPass(empty, reason);
        }

        review ??= new CriticReview(true, "", [], provider, watch.ElapsedMilliseconds);
        await eventLog.AppendAsync(jobId, JobEventTypes.CriticFinished, new CriticFinished(review, skipped)).ConfigureAwait(false);
        return new CriticPass(review, skipped);
    }

    /// <summary>
    /// Asks the repair engine to fix the critic's blocking findings on the branch. Returns the successful outcome (its commit
    /// is the branch's new tip, already tested with the job's test command by the engine), or null. A repair during which a file
    /// of the user's folder changed is returned too: the job must not end as completed.
    /// </summary>
    internal async Task<RepairOutcome?> RepairAsync(
        JobDelivery delivery, string branch, CriticReview review, CancellationToken ct)
    {
        var blocking = Blocking(review);
        var job = delivery.Job;
        var repair = await repairs.RepairAsync(
            new RepairRequest(
                delivery.JobId, null, RepairKind.CriticFeedback, job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker,
                job.TestCommand ?? "", [], blocking, [], null, BaseCommit: job.GuardBase),
            ct).ConfigureAwait(false);
        return IntegrationRepair.Succeeded(repair) || repair.OriginalsChanged ? repair : null;
    }

    /// <summary>What the review blocks, as a repair reads it; its summary when it rejected without a blocking finding.</summary>
    internal static List<string> Blocking(CriticReview review)
    {
        var blocking = review.Findings
            .Where(f => string.Equals(f.Severity, "blocking", StringComparison.OrdinalIgnoreCase))
            .Select(f => $"[{f.Severity}] {(string.IsNullOrEmpty(f.File) ? "" : f.File + ": ")}{f.Message}")
            .ToList();
        if (blocking.Count == 0)
            blocking.Add(review.Summary);
        return blocking;
    }
}

/// <summary>What the critic said, or why it said nothing (<paramref name="Skipped"/>; the review is then an empty approval).</summary>
internal sealed record CriticPass(CriticReview Review, string? Skipped);
