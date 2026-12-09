using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <param name="WinnerVerification">The test run of the winner's tip, <paramref name="WinnerCommit"/> (null without a test command).</param>
public sealed record RaceOutcome(
    string? WinnerId, RaceFinished Finished, CriticReview? WinnerReview,
    VerificationResult? WinnerVerification = null, string? WinnerCommit = null);

/// <summary>
/// Picks the winner of a race among the contestants that finished: those that changed files and pass the job's test
/// command (without one, the build each already passed is enough). With two or more of them the critic reviews each diff
/// and the judge ranks them (one that did not touch existing tests comes first). Writes <c>race.finished</c>; the winner's
/// branch stays, the others' are deleted. Without a winner every branch is deleted too.
/// </summary>
public sealed class RaceArbiter(
    JobVerifier verifier, WorktreeManager worktrees, IEventStore store, IOptions<CapatazOptions> options,
    IDiffCritic? critic, ILogger logger)
{
    private const string NoChangesMarker = "without changing any file";

    public const string ReasonOnlyPassed = "only_passed";
    public const string ReasonRankedByCritic = "ranked_by_critic";
    public const string ReasonRankedBySize = "ranked_by_size_and_cost";

    private sealed class Contender(Subtask subtask, int order, string worker, string branch, decimal cost)
    {
        public string Id => subtask.Id;
        public int Order => order;
        public string Worker => worker;
        public string Branch => branch;
        public decimal Cost => cost;
        public string Status { get; set; } = RaceStatuses.Passed;
        public string? Detail { get; set; }
        public IReadOnlyList<string>? OutputTail { get; set; }
        public CriticReview? Review { get; set; }
        public VerificationResult? Verification { get; set; }
        public string Commit { get; set; } = "";
        public string Diff { get; set; } = "";
        public int ChangedLines { get; set; }
        public IReadOnlyList<string> ModifiedTests { get; set; } = [];
        public bool TouchedTests => ModifiedTests.Count > 0;
        public bool Passed => Status == RaceStatuses.Passed;
    }

    public async Task<RaceOutcome> JudgeAsync(
        string jobId, JobCreated job, Plan plan, ScheduleResult result, string originalPrompt, CancellationToken ct)
    {
        var state = JobProjection.Fold(await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false), DateTimeOffset.UtcNow);

        var contenders = new List<Contender>();
        for (var i = 0; i < plan.Subtasks.Count; i++)
        {
            var subtask = plan.Subtasks[i];
            var s = state.Subtasks.FirstOrDefault(x => x.Id == subtask.Id);
            var c = new Contender(subtask, i, s?.Worker ?? subtask.Worker, JobScheduler.BranchName(jobId, subtask.Id), s?.CostUsd ?? 0m);
            if (!result.Completed.Contains(subtask.Id))
            {
                // A worker that ends without changing a file fails its subtask; for the race that is "no changes".
                c.Status = s?.Reason?.Contains(NoChangesMarker, StringComparison.Ordinal) == true
                    ? RaceStatuses.NoChanges : RaceStatuses.NotRun;
                c.Detail = s?.Reason ?? "the subtask did not finish";
            }
            else if (s?.NoChanges == true)
            {
                c.Status = RaceStatuses.NoChanges;
            }
            else if (await worktrees.ResolveCommitAsync(job.RepoPath, c.Branch, ct).ConfigureAwait(false) is { } tip)
            {
                c.Commit = tip;
            }
            else
            {
                c.Status = RaceStatuses.NotRun;
                c.Detail = "its branch does not exist";
            }
            contenders.Add(c);
        }

        var testCommand = job.TestCommand;
        await Task.WhenAll(contenders.Where(c => c.Passed).Select(c => CheckAsync(jobId, job, c, testCommand, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var passed = contenders.Where(c => c.Passed).ToList();
        if (passed.Count >= 2 && critic is not null && options.Value.Race.UseCritic)
            await Task.WhenAll(passed.Select(c => ReviewAsync(job, c, originalPrompt, ct))).ConfigureAwait(false);

        string? winnerId = null;
        string reason = RaceStatuses.NoWinner;
        CriticReview? winnerReview = null;
        Contender? winner = null;
        var discarded = new List<string>();
        if (passed.Count > 0)
        {
            var ranked = RaceJudge.Rank(passed.Select(c =>
                new RaceCandidate(c.Id, c.Worker, c.Branch, c.Review, c.ChangedLines, c.Cost, c.Order, c.TouchedTests)));
            winnerId = ranked[0].SubtaskId;
            winnerReview = ranked[0].Review;
            winner = passed.First(c => c.Id == winnerId);
            reason = passed.Count == 1 ? ReasonOnlyPassed
                : passed.Any(c => c.Review is not null) ? ReasonRankedByCritic
                : ReasonRankedBySize;
        }

        // Without a winner every branch goes too (winnerId is null, so nobody is spared).
        foreach (var loser in contenders.Where(c => c.Id != winnerId))
        {
            try
            {
                if (!await worktrees.BranchExistsAsync(job.RepoPath, loser.Branch, ct).ConfigureAwait(false))
                    continue;
                await worktrees.DeleteBranchAsync(job.RepoPath, loser.Branch, ct).ConfigureAwait(false);
                discarded.Add(loser.Branch);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch} of a race loser", jobId, loser.Branch);
            }
        }

        var entries = contenders
            .Select(c => new RaceEntry(c.Id, c.Worker, c.Branch, c.Status, c.Detail, c.Review, c.OutputTail))
            .ToList();
        var finished = new RaceFinished(winnerId, reason, entries, discarded);
        await store.AppendAsync(jobId, JobEventTypes.RaceFinished, finished, new EventScope(jobId, null), CancellationToken.None)
            .ConfigureAwait(false);
        return new RaceOutcome(winnerId, finished, winnerReview, winner?.Verification, winner?.Commit);
    }

    /// <summary>Measures the contender's diff and, with a test command, runs it on the tip of its branch.</summary>
    private async Task CheckAsync(string jobId, JobCreated job, Contender c, string? testCommand, CancellationToken ct)
    {
        try
        {
            c.Diff = await worktrees.DiffAsync(job.RepoPath, job.BaseCommit, c.Branch, ct).ConfigureAwait(false);
            c.ChangedLines = CountChangedLines(c.Diff);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: could not compute the diff of {Branch}", jobId, c.Branch);
            c.Diff = "";
            c.ChangedLines = int.MaxValue;
        }

        try
        {
            var isTest = TestFilePatterns.Matcher(RepoConfig.Load(job.RepoPath)?.TestFilePatterns);
            var nameStatus = await worktrees.DiffNameStatusAsync(job.RepoPath, job.BaseCommit, c.Branch, ct).ConfigureAwait(false);
            var report = TestGuard.Analyze(nameStatus, "", isTest);
            c.ModifiedTests = [.. report.ModifiedTests, .. report.DeletedTests];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: could not tell whether {Branch} touched existing tests", jobId, c.Branch);
        }

        if (string.IsNullOrWhiteSpace(testCommand))
            return;

        try
        {
            var verification = await verifier.VerifyQuietAsync(jobId, job.RepoPath, c.Commit, testCommand, c.Id, ct).ConfigureAwait(false);
            c.Verification = verification;
            if (verification.Passed)
                return;
            c.Status = RaceStatuses.FailedTests;
            c.Detail = verification.TimedOut ? "the tests timed out" : $"the tests failed with exit code {verification.ExitCode}";
            c.OutputTail = verification.OutputTail;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the tests of {Branch} could not run", jobId, c.Branch);
            c.Status = RaceStatuses.FailedTests;
            c.Detail = $"the tests could not run: {ex.Message}";
        }
    }

    private async Task ReviewAsync(JobCreated job, Contender c, string originalPrompt, CancellationToken ct)
    {
        try
        {
            // The contestant's own worker, so the critic picks a provider of another model family.
            c.Review = await critic!.ReviewAsync(new CriticRequest(job.RepoPath, originalPrompt, c.Diff, c.Worker, c.Branch, ModifiedTests: c.ModifiedTests), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The critic could not review {Branch}; the race goes on without its review", c.Branch);
        }
    }

    private static int CountChangedLines(string diff)
    {
        var count = 0;
        foreach (var line in diff.Split('\n'))
        {
            if ((line.StartsWith('+') && !line.StartsWith("+++")) || (line.StartsWith('-') && !line.StartsWith("---")))
                count++;
        }
        return count;
    }
}
