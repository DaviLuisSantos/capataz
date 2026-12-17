using Capataz.Core.Events;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Has the integrated commit reviewed by the critic and its repro test checked.</summary>
internal sealed class IntegrationReviewer(
    CriticStep critic, ReproStep repro, JobVerifier verifier, JobEnder ender, IOptions<CapatazOptions> options)
{
    /// <summary>
    /// The final commit (the repair's, when the critic had one made) and why the auto-merge is held, if it is; null after
    /// writing the terminal event of a job cancelled here.
    /// </summary>
    /// <param name="priorReview">A review the critic already made of the same diff (a race winner's); it is reused.</param>
    internal async Task<ReviewedCommit?> ReviewAsync(
        JobDelivery delivery, string branch, string commit, CriticReview? priorReview, CancellationToken ct, CancellationToken shutdown)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var o = options.Value;
        var reviewOn = priorReview is not null || (critic.Enabled && (job.Review || o.Critic.Enabled));
        // A bug fix is expected to bring a test that fails without the fix. It only holds the auto-merge, never fails the job.
        var reproTask = job.ReproTest && !string.IsNullOrWhiteSpace(job.TestCommand)
            ? repro.ReproAsync(jobId, job, commit, ct)
            : Task.FromResult<string?>(null);
        if (o.Critic.AutoRepairBlocking)
        {
            // The critic may change the commit with a repair: the repro check runs first, on the tested commit.
            await reproTask.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
                return null;
            }
        }
        // Otherwise both only read the integrated commit and run at once.
        var criticTask = reviewOn
            ? critic.ReviewAsync(delivery, branch, ct, priorReview)
            : Task.FromResult<CriticPass?>(null);
        await Task.WhenAll(reproTask, criticTask).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
            return null;
        }
        var reproHeld = reproTask.Result;
        var pass = criticTask.Result;

        var reviewHeld = pass is { Skipped: null, Review.Approved: false };
        if (reviewHeld && o.Critic.AutoRepairBlocking)
        {
            var criticRepair = await critic.RepairAsync(delivery, branch, pass!.Review, ct).ConfigureAwait(false);
            if (criticRepair is not null)
            {
                commit = criticRepair.Commit!;
                // The repair engine ran the test command on its commit; the critic then looks once more. Both passing
                // releases the auto-merge.
                if (!string.IsNullOrWhiteSpace(job.TestCommand))
                    await verifier.ReuseAsync(jobId, commit, job.TestCommand!, IntegrationRepair.Passed(criticRepair.LastOutput)).ConfigureAwait(false);
                var second = await critic.ReviewAsync(delivery, branch, ct).ConfigureAwait(false);
                reviewHeld = second is not { Skipped: null, Review.Approved: true };
            }
        }

        var reasons = new[]
        {
            reviewHeld ? "the review found problems" : null,
            reproHeld,
        }.Where(r => r is not null).ToList();
        var held = reasons.Count == 0 ? null : string.Join("; ", reasons);
        return new ReviewedCommit(commit, held);
    }
}

/// <param name="Held">Why the branch must not be merged automatically; null when nothing holds it.</param>
internal sealed record ReviewedCommit(string Commit, string? Held);
