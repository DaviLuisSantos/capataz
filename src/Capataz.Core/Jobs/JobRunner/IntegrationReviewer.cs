using Capataz.Core.Events;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Has the integrated commit reviewed by the critic, its repro test checked and the strength of its tests measured.</summary>
internal sealed class IntegrationReviewer(
    CriticStep critic, ReproStep repro, TestStrengthStep strength, CheckStep checks, JobVerifier verifier, JobEnder ender,
    IOptions<CapatazOptions> options)
{
    private const string NotRepaired = "review findings could not be repaired";

    /// <summary>
    /// Starts the critic and the repro check on the integrated commit while it is still being verified. Null when there is
    /// nothing to bring forward: the option is off, the review was already made, or the job has no test command to wait for.
    /// </summary>
    internal SpeculativeReview? StartSpeculative(
        JobDelivery delivery, IntegratedCommit integrated, CriticReview? priorReview, CancellationToken ct)
    {
        var job = delivery.Job;
        var o = options.Value;
        if (!o.SpeculativeReview || priorReview is not null || string.IsNullOrWhiteSpace(job.TestCommand))
            return null;

        var reviewOn = ReviewOn(job, o);
        // With a single verification slot the repro check would only make the verification wait (0 = no limit).
        var reproOn = job.ReproTest && o.MaxConcurrentVerifications != 1;
        if (!reviewOn && !reproOn)
            return null;

        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The critic reads the commit, not the branch: a repair moves the branch.
        return new SpeculativeReview(
            integrated.Commit,
            reviewOn ? critic.ReviewAsync(delivery, integrated.Branch, stop.Token, at: integrated.Commit) : null,
            reproOn ? repro.ReproAsync(delivery.JobId, job, integrated.Commit, stop.Token) : null,
            stop);
    }

    private bool ReviewOn(JobCreated job, CapatazOptions o) => critic.Enabled && !job.ReviewOff && (job.Review || o.Critic.Enabled);

    /// <summary>
    /// The final commit (the repair's, when the critic had one made) and why the auto-merge is held, if it is; null after
    /// writing the terminal event of a job cancelled or failed here.
    /// </summary>
    /// <param name="priorReview">A review the critic already made of the same diff (a race winner's); it is reused.</param>
    /// <param name="speculative">
    /// What <see cref="StartSpeculative"/> started: used when <paramref name="commit"/> is still the commit it looked at,
    /// discarded otherwise.
    /// </param>
    /// <param name="stages">
    /// The stages of the kind <paramref name="commit"/> passed: the critic is told of them, and a repair it asks for must pass them again.
    /// </param>
    internal async Task<ReviewedCommit?> ReviewAsync(
        JobDelivery delivery, string branch, string commit, CriticReview? priorReview, CancellationToken ct, CancellationToken shutdown,
        SpeculativeReview? speculative = null, IReadOnlyList<CheckFinished>? stages = null)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        var o = options.Value;
        // A repair may hand back the very commit whose review was already discarded: that one starts over too.
        if (speculative is not null
            && (speculative.Discarded || !string.Equals(speculative.Commit, commit, StringComparison.OrdinalIgnoreCase)))
        {
            await speculative.DiscardAsync().ConfigureAwait(false);
            speculative = null;
        }

        var reviewOn = priorReview is not null || ReviewOn(job, o);
        // A bug fix is expected to bring a test that fails without the fix. It only holds the auto-merge, never fails the job.
        var reproTask = speculative?.Repro
            ?? (job.ReproTest && !string.IsNullOrWhiteSpace(job.TestCommand)
                ? repro.ReproAsync(jobId, job, commit, ct)
                : Task.FromResult<string?>(null));
        if (o.Critic.AutoRepairBlocking)
        {
            // The critic may change the commit with a repair: the repro check runs first, on the tested commit.
            await reproTask.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                if (speculative is not null)
                    await speculative.DiscardAsync().ConfigureAwait(false);
                await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
                return null;
            }
        }
        // Otherwise both only read the integrated commit and run at once.
        var criticTask = speculative?.Critic
            ?? (reviewOn
                ? critic.ReviewAsync(delivery, branch, ct, priorReview, stages: stages)
                : Task.FromResult<CriticPass?>(null));
        await Task.WhenAll(reproTask, criticTask).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
            return null;
        }
        var reproHeld = reproTask.Result;
        var pass = criticTask.Result;

        var reviewHeld = pass is { Skipped: null, Review.Approved: false };
        CheckStepResult? rechecked = null;
        if (reviewHeld && o.Critic.AutoRepairBlocking && stages is { Count: > 0 })
        {
            var accepted = new CheckStepResult(commit, false, null, [], stages);
            var repaired = await checks.RepairAsync(delivery, branch, accepted, RepairKind.CriticFeedback,
                CriticStep.Blocking(pass!.Review), NotRepaired, keepAccepted: true, ct).ConfigureAwait(false);
            if (repaired.Cancelled)
            {
                await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
                return null;
            }
            if (repaired.Commit is not { } better)
            {
                await ender.FailNeedsHumanAsync(jobId, job, delivery.Completed, repaired.FailureDetail!, repaired.LastOutput, repaired.Cause,
                    repaired.RepairReason).ConfigureAwait(false);
                return null;
            }
            if (!string.Equals(better, commit, StringComparison.OrdinalIgnoreCase))
            {
                (commit, rechecked) = (better, repaired);
                var second = await critic.ReviewAsync(delivery, branch, ct, stages: repaired.Stages).ConfigureAwait(false);
                reviewHeld = second is not { Skipped: null, Review.Approved: true };
            }
        }
        else if (reviewHeld && o.Critic.AutoRepairBlocking)
        {
            var criticRepair = await critic.RepairAsync(delivery, branch, pass!.Review, ct).ConfigureAwait(false);
            if (criticRepair is { OriginalsChanged: true })
            {
                await ender.FailNeedsHumanAsync(
                    jobId, job, delivery.Completed, NotRepaired, criticRepair.LastOutput, criticRepair.Cause,
                    criticRepair.LastReason).ConfigureAwait(false);
                return null;
            }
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
        // Last, on the final commit: it only informs, so it neither adds to the reasons nor changes the commit.
        await strength.CheckAsync(jobId, job, commit, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            await ender.AppendCancelledAsync(jobId, job.RepoPath, delivery.Completed, shutdown).ConfigureAwait(false);
            return null;
        }
        return new ReviewedCommit(commit, held, rechecked);
    }
}

/// <param name="Held">Why the branch must not be merged automatically; null when nothing holds it.</param>
/// <param name="Rechecked">
/// What the stages said of a commit that a repair of the review made: nobody has looked at it yet. Null when there was none.
/// </param>
internal sealed record ReviewedCommit(string Commit, string? Held, CheckStepResult? Rechecked = null);

/// <summary>The critic and the repro check running on a commit that is still being verified.</summary>
/// <param name="critic">Null when the critic was not started.</param>
/// <param name="repro">Null when the repro check was not started.</param>
/// <param name="stop">Cancels both; owned by this object.</param>
internal sealed class SpeculativeReview(
    string commit, Task<CriticPass?>? critic, Task<string?>? repro, CancellationTokenSource stop)
{
    private Task? _discard;

    internal string Commit => commit;

    internal Task<CriticPass?>? Critic => critic;

    internal Task<string?>? Repro => repro;

    internal bool Discarded => _discard is not null;

    /// <summary>
    /// Cancels what still runs and waits for it to end, so that it writes no event afterwards. Does not throw what the two
    /// threw; safe to call again, and after both ended.
    /// </summary>
    internal Task DiscardAsync() => _discard ??= StopAsync();

    private async Task StopAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(critic ?? Task.CompletedTask, repro ?? Task.CompletedTask)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stop.Dispose();
    }
}
