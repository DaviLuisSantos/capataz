using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Runs the integration stages on the integrated commit, sending what they find back to be repaired. A repair that leaves the
/// commit worse than the best one so far (<see cref="CheckScore"/>) is taken off the branch, and one that passes the stages must
/// also pass the job's test command.
/// </summary>
public sealed class CheckStep(CheckPipeline pipeline, BranchRepairs repairs, RepairUndo undo, IOptions<CapatazOptions> options)
{
    /// <summary>The same detail as a failure of the first verification: it is the same command that fails.</summary>
    internal const string TestsFailed = "integration tests failed and could not be repaired";

    private const string ChecksFailed = "checks failed and could not be repaired";
    private const string Integration = "integration";

    /// <summary>The commit that passed (a repair's, when there was one), a failure or a cancellation.</summary>
    /// <param name="commit">The tip of the branch, already accepted by the job's test command.</param>
    public Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, string commit, CancellationToken ct) =>
        RunAsync(delivery, branch, commit, null, ct);

    /// <summary>
    /// Repairs what a review blocks in an accepted commit; the stages and the test command then decide on the result, with repairs
    /// of their own. None of them waits long for quota (<see cref="RepairRequest.HoldsAccepted"/>): without it, the accepted commit is
    /// delivered. When they can no longer pass, the branch goes back to the accepted commit and <paramref name="accepted"/> is
    /// returned: it is up to the caller to deliver it as not approved by the review. A repair that fails, changes nothing or is not
    /// allowed (no repair rounds) is a failure, or ends the same way with <paramref name="keepAccepted"/>. A problem only the user
    /// can fix is always a failure.
    /// </summary>
    /// <param name="failureDetail">The detail of the failure when the findings could not be repaired.</param>
    /// <param name="keepAccepted">Whether the accepted commit is still worth delivering when there was no repair.</param>
    public async Task<CheckStepResult> RepairAsync(JobDelivery delivery, string branch, CheckStepResult accepted, RepairKind kind,
        IReadOnlyList<string> findings, string failureDetail, bool keepAccepted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var failure = new CheckStepResult(null, false, failureDetail, findings);
        if (options.Value.Checks.MaxRepairRounds <= 0)
            return keepAccepted ? accepted : failure;

        var (job, commit) = (delivery.Job, accepted.Commit!);
        var request = Request(delivery, branch, kind, job.TestCommand ?? "", findings) with { HoldsAccepted = true };
        var mark = await undo.MarkAsync(delivery.JobId, ct).ConfigureAwait(false);
        RepairOutcome outcome;
        try
        {
            outcome = await repairs.Repair(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await repairs.RollBack(job.RepoPath, branch, commit, null).ConfigureAwait(false);
            throw;
        }
        if (!IntegrationRepair.Succeeded(outcome) || string.Equals(outcome.Commit, commit, StringComparison.OrdinalIgnoreCase))
        {
            var moved = await repairs.RollBack(job.RepoPath, branch, commit, null).ConfigureAwait(false);
            var outOfQuota = FailureClassifier.ComesBack(outcome.LastReason);
            if (!keepAccepted && !outOfQuota || outcome.Cause is not null)
                return failure with { Cause = outcome.Cause, RepairReason = outcome.LastReason };
            if (!moved)
                throw Moved(branch, commit);
            await undo.RestoreAsync(delivery.JobId, mark, commit, accepted.Stages ?? []).ConfigureAwait(false);
            return accepted;
        }

        var result = await RunAsync(delivery, branch, outcome.Commit!, RepairedCommit.Of(job, request, outcome), ct, holdsAccepted: true).ConfigureAwait(false);
        if (result.Commit is not null)
            return result;

        var back = await repairs.RollBack(job.RepoPath, branch, commit, null).ConfigureAwait(false);
        if (result.Cancelled)
            return result;
        if (back)
            await undo.RestoreAsync(delivery.JobId, mark, commit, accepted.Stages ?? []).ConfigureAwait(false);
        if (result.Cause is not null)
            return result;
        return back ? accepted : throw Moved(branch, commit);
    }

    /// <summary>The point of the log <see cref="UndoAsync"/> goes back to.</summary>
    internal Task<long> MarkAsync(string jobId, CancellationToken ct) => undo.MarkAsync(jobId, ct);

    /// <summary>
    /// Takes an accepted repair off the branch, which goes back to <paramref name="best"/>, and has the log say again what it said
    /// of that commit. Not cancellable: half of it would mix two commits.
    /// </summary>
    /// <param name="mark">Where the log was before the repair (<see cref="MarkAsync"/>).</param>
    /// <param name="discarded">The commit taken off: the tip of the branch.</param>
    internal async Task UndoAsync(JobDelivery delivery, string branch, CheckStepResult best, long mark, string discarded)
    {
        var commit = best.Commit!;
        if (!await repairs.RollBack(delivery.Job.RepoPath, branch, commit, discarded).ConfigureAwait(false))
            throw Moved(branch, commit);
        await undo.RestoreAsync(delivery.JobId, mark, commit, best.Stages ?? []).ConfigureAwait(false);
    }

    /// <param name="repaired">The repair that made <paramref name="commit"/>; null when the test command already accepted it.</param>
    private async Task<CheckStepResult> RunAsync(JobDelivery delivery, string branch, string commit, RepairedCommit? repaired,
        CancellationToken ct, bool holdsAccepted = false)
    {
        var (jobId, job) = (delivery.JobId, delivery.Job);
        Attempt? best = null;
        try
        {
            for (var round = 0; ; round++)
            {
                var run = await pipeline.RunAsync(jobId, job, Integration, commit, ct).ConfigureAwait(false);
                if (run.Cancelled)
                    return await CancelledAsync().ConfigureAwait(false);

                Attempt attempt;
                if (run.Passed)
                {
                    var test = repaired is null ? null : await repairs.Test(delivery, repaired, ct).ConfigureAwait(false);
                    if (test is { Cancelled: true } || ct.IsCancellationRequested)
                        return await CancelledAsync().ConfigureAwait(false);
                    if (test is not { Passed: false })
                        return new CheckStepResult(commit, false, null, [], run.Stages.Count > 0 ? run.Stages : null);
                    attempt = new Attempt(commit, repaired, run, RepairKind.IntegrationTest, job.TestCommand!, test.OutputTail, TestsFailed);
                }
                else
                {
                    // The pipeline stops at the blocking stage that failed: it is the last one.
                    var failed = run.Stages[^1];
                    var stages = await pipeline.StagesAsync(job, Integration, commit, ct).ConfigureAwait(false);
                    var stage = stages.First(s => s.Id == failed.Stage);
                    attempt = new Attempt(commit, repaired, run, RepairKind.CheckFindings, stage.Command,
                        CheckFindings.ForRepair(failed.Findings, failed.OutputTail), ChecksFailed)
                    {
                        // Only a report of findings tells the engine a worse attempt from a better one.
                        FailedCheck = stage.ReportsJson ? failed : null,
                        PromoteWarnings = stage.PromoteWarnings,
                        Parse = stage.Parse,
                        Frames = stage.Frames,
                        Misplaced = [.. failed.Findings.Where(IsStray).Select(f => f.File).OfType<string>()],
                    };
                }

                // The next repair starts from the tip of the branch: a worse commit must not be there, nor stay after a failure.
                string? regression = null;
                if (best is not null && CheckScore.Of(run).CompareTo(CheckScore.Of(best.Run)) < 0)
                {
                    if (!await repairs.RollBack(job.RepoPath, branch, best.Commit, commit).ConfigureAwait(false))
                        throw Moved(branch, best.Commit);
                    await undo.RestoreAsync(jobId, best.Mark, best.Commit, best.Run.Stages).ConfigureAwait(false);
                    regression = CheckScore.Regression(best.Run, run);
                }
                else
                {
                    best = attempt with { Mark = await undo.MarkAsync(jobId, ct).ConfigureAwait(false) };
                }

                var failure = new CheckStepResult(null, false, best.FailureDetail, best.Tail);
                if (round >= options.Value.Checks.MaxRepairRounds)
                    return failure;

                // Last, since the prompt keeps the end of the tail.
                var request = Request(delivery, branch, best.Kind, best.Command, regression is null ? best.Tail : [.. best.Tail, regression])
                    with { FailedCheck = best.FailedCheck, PromoteWarnings = best.PromoteWarnings, CheckParse = best.Parse, Misplaced = best.Misplaced, Frames = best.Frames, HoldsAccepted = holdsAccepted };
                var outcome = await repairs.Repair(request, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return await CancelledAsync().ConfigureAwait(false);
                if (!IntegrationRepair.Succeeded(outcome))
                {
                    // The engine knows only the stage it repaired: what it left is kept if the others agree.
                    if (outcome.BestCommit is { } left)
                    {
                        var kept = await pipeline.RunAsync(jobId, job, Integration, left, ct).ConfigureAwait(false);
                        if (kept.Cancelled)
                            return await CancelledAsync().ConfigureAwait(false);
                        if (CheckScore.Of(kept).CompareTo(CheckScore.Of(best.Run)) > 0)
                            return failure with { Cause = outcome.Cause, LastOutput = outcome.LastOutput, RepairReason = outcome.LastReason };
                    }

                    // The attempts that failed left their commits on the branch.
                    if (await repairs.RollBack(job.RepoPath, branch, best.Commit, null).ConfigureAwait(false) && outcome.BestCommit is not null)
                        await undo.RestoreAsync(jobId, best.Mark, best.Commit, best.Run.Stages).ConfigureAwait(false);
                    return failure with { Cause = outcome.Cause, RepairReason = outcome.LastReason };
                }

                // A green test can be a false green: the repair may have undone the workers' change in production code.
                if (best.Kind == RepairKind.IntegrationTest
                    && await repairs.Undone(job, best.Commit, outcome.Commit!, ct).ConfigureAwait(false) is { Count: > 0 } undone)
                {
                    if (await repairs.RollBack(job.RepoPath, branch, best.Commit, outcome.Commit).ConfigureAwait(false))
                        await undo.RestoreAsync(jobId, best.Mark, best.Commit, best.Run.Stages).ConfigureAwait(false);
                    return failure with { FailureDetail = IntegrationVerifier.UndoneDetail(undone), LastOutput = outcome.LastOutput };
                }

                // A repair that changed nothing leaves the commit as tested as it was.
                repaired = string.Equals(outcome.Commit, best.Commit, StringComparison.OrdinalIgnoreCase)
                    ? best.Repaired
                    : RepairedCommit.Of(job, request, outcome);
                commit = outcome.Commit!;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await CancelledAsync().ConfigureAwait(false);
        }

        static bool IsStray(CheckFinding finding) => finding is { Severity: "blocking", Rule: StrayFiles.Rule };

        // Once something was repaired, what is on the branch may be worse than the best commit, or not judged yet.
        async Task<CheckStepResult> CancelledAsync()
        {
            if (best is not null)
                await repairs.RollBack(job.RepoPath, branch, best.Commit, null).ConfigureAwait(false);
            return new CheckStepResult(null, true, null, []);
        }
    }

    private static RepairRequest Request(JobDelivery delivery, string branch, RepairKind kind, string command, IReadOnlyList<string> tail) =>
        new(delivery.JobId, null, kind, delivery.Job.RepoPath, branch, delivery.OriginalPrompt, delivery.DefaultWorker, command, [], tail, [],
            null, BaseCommit: delivery.Job.GuardBase);

    private static InvalidOperationException Moved(string branch, string commit) =>
        new($"The branch {branch} could not be moved back to {commit}: its tip is not the repair's.");

    /// <summary>A commit that did not pass, and the repair it asks for.</summary>
    private sealed record Attempt(string Commit, RepairedCommit? Repaired, CheckRun Run, RepairKind Kind, string Command,
        IReadOnlyList<string> Tail, string FailureDetail)
    {
        public CheckFinished? FailedCheck { get; init; }

        public IReadOnlyList<string>? PromoteWarnings { get; init; }

        public string? Parse { get; init; }

        public StageFrames? Frames { get; init; }

        public IReadOnlyList<string>? Misplaced { get; init; }

        /// <summary>Where the log was once this commit was judged (<see cref="RepairUndo.MarkAsync"/>).</summary>
        public long Mark { get; init; }
    }
}
