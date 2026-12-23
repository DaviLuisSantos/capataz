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
/// command (without one, the build each already passed is enough). With two or more of them the judge ranks them in layers:
/// one that did not touch existing tests; one whose own tests reproduce the bug (<c>job.ReproTest</c>); one that added tests;
/// the smallest diff. A group still tied after those goes to an independent tie judge (a model of another family, over the
/// diffs in random order); without a verdict the first of the ranking wins. Writes <c>race.finished</c>; the winner's
/// branch stays, the others' are deleted. Without a winner every branch is deleted too.
/// </summary>
public sealed class RaceArbiter(
    JobVerifier verifier, WorktreeManager worktrees, IEventStore store, IOptions<CapatazOptions> options,
    IDiffCritic? critic, ILogger logger,
    IRaceTieJudge? tieJudge = null, ReproChecker? repro = null, Random? random = null)
{
    // The per-candidate critic no longer runs before the ranking; the parameter stays for the callers that still pass it.
    private readonly IDiffCritic? _critic = critic;
    private readonly IRaceTieJudge? _tieJudge = tieJudge;
    private readonly ReproChecker? _repro = repro;
    private readonly Random? _random = random;

    public const string ReasonRankedByRepro = "ranked_by_repro";
    public const string ReasonRankedByTests = "ranked_by_tests";
    public const string ReasonRankedByJudge = "ranked_by_judge";

    private const string NoChangesMarker = "without changing any file";

    public const string ReasonOnlyPassed = "only_passed";
    public const string ReasonRankedByCritic = "ranked_by_critic";
    public const string ReasonRankedBySize = "ranked_by_size_and_cost";

    public const string LayerOnly = "only", LayerRepro = "repro", LayerTests = "tests", LayerSize = "size", LayerJudge = "judge";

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
        public VerificationResult? Verification { get; set; }
        public string Commit { get; set; } = "";
        public string Diff { get; set; } = "";
        public int ChangedLines { get; set; }
        public int ChangedFiles { get; set; }
        public int AddedTests { get; set; }
        public bool ReproPassed { get; set; }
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
        var isTest = TestMatcher(job.RepoPath);
        await Task.WhenAll(contenders.Where(c => c.Passed).Select(c => CheckAsync(jobId, job, c, testCommand, isTest, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var passed = contenders.Where(c => c.Passed).ToList();
        if (passed.Count >= 2 && job.ReproTest && options.Value.Race.ReproPerCandidate && _repro is not null
            && !string.IsNullOrWhiteSpace(testCommand))
        {
            // One after the other: the repro's worktree has a fixed name per job.
            foreach (var c in passed)
                await ReproAsync(jobId, job, c, testCommand, isTest, ct).ConfigureAwait(false);
        }

        string? winnerId = null;
        string reason = RaceStatuses.NoWinner;
        string? layer = null;
        Contender? winner = null;
        var discarded = new List<string>();
        if (passed.Count > 0)
        {
            var ranked = RaceJudge.Rank(passed.Select(c =>
                new RaceCandidate(c.Id, c.Worker, c.Branch, null, c.ChangedLines, c.Cost, c.Order, c.TouchedTests,
                    c.ReproPassed, c.AddedTests, c.ChangedFiles)));
            var top = ranked[0];
            (layer, reason) = passed.Count == 1 ? (LayerOnly, ReasonOnlyPassed) : Decided(ranked, ranked.Count > 1 ? ranked[1] : null);

            var tied = RaceJudge.TopTie(ranked, options.Value.Race.TieTolerance);
            if (passed.Count >= 2 && tied.Count >= 2 && options.Value.Race.UseCritic && _tieJudge is not null)
            {
                var picked = await PickAsync(jobId, job, tied.Select(t => passed.First(c => c.Id == t.SubtaskId)).ToList(), originalPrompt, ct)
                    .ConfigureAwait(false);
                if (picked is not null)
                {
                    top = ranked.First(r => r.SubtaskId == picked);
                    (layer, reason) = (LayerJudge, ReasonRankedByJudge);
                }
                else
                {
                    (layer, reason) = (LayerSize, ReasonRankedBySize);
                }
            }
            else if (passed.Count >= 2 && tied.Count >= 2)
            {
                (layer, reason) = (LayerSize, ReasonRankedBySize);
            }

            winnerId = top.SubtaskId;
            winner = passed.First(c => c.Id == winnerId);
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
            .Select(c => new RaceEntry(c.Id, c.Worker, c.Branch, c.Status, c.Detail, null, c.OutputTail))
            .ToList();
        var finished = new RaceFinished(winnerId, reason, entries, discarded, layer);
        await store.AppendAsync(jobId, JobEventTypes.RaceFinished, finished, new EventScope(jobId, null), CancellationToken.None)
            .ConfigureAwait(false);
        return new RaceOutcome(winnerId, finished, null, winner?.Verification, winner?.Commit);
    }

    /// <summary>Measures the contender's diff and, with a test command, runs it on the tip of its branch.</summary>
    private async Task CheckAsync(
        string jobId, JobCreated job, Contender c, string? testCommand, Func<string, bool> isTest, CancellationToken ct)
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
            var nameStatus = await worktrees.DiffNameStatusAsync(job.RepoPath, job.BaseCommit, c.Branch, ct).ConfigureAwait(false);
            // Without the unified diff only the protected files can be flagged here: a contender that changed CI
            // configuration or a lockfile on its own is out of the race.
            var report = TestGuard.Analyze(nameStatus, "", isTest, ProtectedFiles.For(options.Value.ProtectedFiles, job.Prompt),
                job.TestsMayChange);
            c.ModifiedTests = [.. report.ModifiedTests, .. report.DeletedTests];
            (c.ChangedFiles, c.AddedTests) = CountFiles(nameStatus, isTest);
            if (report.Tampered)
            {
                c.Status = RaceStatuses.Tampered;
                c.Detail = TestGuard.Describe(report);
                return;
            }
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

    /// <summary>Runs the job's repro check on the contender's tip: its own tests must fail without its fix.</summary>
    private async Task ReproAsync(
        string jobId, JobCreated job, Contender c, string testCommand, Func<string, bool> isTest, CancellationToken ct)
    {
        try
        {
            var checkedRepro = await _repro!.CheckAsync(
                jobId, job.RepoPath, job.BaseCommit, c.Commit, testCommand, job.BuildCommand, isTest, ct).ConfigureAwait(false);
            c.ReproPassed = checkedRepro.Outcome == ReproOutcomes.Reproduced;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the repro check of {Branch} failed; it counts as not reproduced", jobId, c.Branch);
        }
    }

    /// <summary>Asks the tie judge to pick among the tied contenders (shuffled); the id it chose, or null.</summary>
    private async Task<string?> PickAsync(
        string jobId, JobCreated job, List<Contender> group, string originalPrompt, CancellationToken ct)
    {
        try
        {
            var rnd = _random ?? Random.Shared;
            for (var i = group.Count - 1; i > 0; i--)
            {
                var j = rnd.Next(i + 1);
                (group[i], group[j]) = (group[j], group[i]);
            }
            var request = new RaceTieRequest(
                job.RepoPath, originalPrompt, [.. group.Select(c => new RaceTieEntry(c.Id, c.Worker, c.Diff))],
                [.. group.Select(c => c.Worker).Distinct(StringComparer.OrdinalIgnoreCase)]);
            var verdict = await _tieJudge!.PickAsync(request, ct).ConfigureAwait(false);
            if (verdict is not null && group.Any(c => c.Id == verdict.WinnerId))
                return verdict.WinnerId;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the tie judge failed; the race keeps the ranked order", jobId);
        }
        return null;
    }

    /// <summary>The layer that put the first of <paramref name="ranked"/> ahead of the second, and its reason.</summary>
    private static (string Layer, string Reason) Decided(IReadOnlyList<RaceCandidate> ranked, RaceCandidate? second)
    {
        var first = ranked[0];
        if (second is null) return (LayerOnly, ReasonOnlyPassed);
        if (first.TouchedTests != second.TouchedTests) return (LayerTests, ReasonRankedByTests);
        if (first.ReproPassed != second.ReproPassed) return (LayerRepro, ReasonRankedByRepro);
        if ((first.AddedTests > 0) != (second.AddedTests > 0)) return (LayerTests, ReasonRankedByTests);
        return (LayerSize, ReasonRankedBySize);
    }

    private static Func<string, bool> TestMatcher(string repoPath)
    {
        try
        {
            return TestFilePatterns.Matcher(RepoConfig.Load(repoPath)?.TestFilePatterns);
        }
        catch (Exception)
        {
            return TestFilePatterns.Matcher(null);
        }
    }

    /// <summary>Files changed and test files added, from a <c>git diff --name-status</c> listing.</summary>
    private static (int Files, int AddedTests) CountFiles(string nameStatus, Func<string, bool> isTest)
    {
        int files = 0, added = 0;
        foreach (var line in nameStatus.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            files++;
            if (parts[0].StartsWith('A') && isTest(parts[^1]))
                added++;
        }
        return (files, added);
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
