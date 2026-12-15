using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RaceArbiterTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static FakeWorkerOptions Failing => new() { Name = "fake-fail", FileName = "fail.txt" };

    private static FakeWorkerOptions Writer(string name, string file) => new() { Name = name, FileName = file };

    private static RaceArbiter Arbiter(
        CoreHarness h, IDiffCritic? critic = null, IRaceTieJudge? tieJudge = null, bool repro = false, Random? random = null)
    {
        var options = Options.Create(h.Options);
        var verifier = new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths);
        return new RaceArbiter(
            verifier, h.Worktrees, h.Store, options, critic, NullLogger.Instance,
            tieJudge, repro ? new ReproChecker(h.Worktrees, verifier, h.Paths) : null, random);
    }

    /// <summary>A contestant whose build fails (the build needs a.txt).</summary>
    private const string NeedsA = "git cat-file -e HEAD:a.txt";

    /// <summary>Runs every contestant to the end, as the job runner does before it asks the arbiter to judge.</summary>
    private static async Task<(string JobId, JobCreated Job, Plan Plan, ScheduleResult Result)> RunAsync(
        CoreHarness h, TempGitRepo repo, string[] workers, string? testCommand = null, string? buildCommand = null,
        bool reproTest = false)
    {
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand, prompt: "Add the files", configure: j => j with
        {
            AllowedWorkers = workers, TestCommand = testCommand, Race = workers.Length, ReproTest = reproTest,
        });
        var plan = RaceRoster.Plan(job.Prompt, workers);
        await h.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), new EventScope(jobId, null));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        return (jobId, job, plan, result);
    }

    private static string Branch(string jobId, int i) => JobScheduler.BranchName(jobId, RaceRoster.SubtaskId(i));

    [Fact]
    public async Task Without_a_winner_every_existing_branch_is_deleted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Failing);
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-noop", "fake-fail"], buildCommand: NeedsA);
        var before = new[]
        {
            await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)),
            await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)),
        };

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Null(outcome.WinnerId);
        Assert.Null(outcome.WinnerReview);
        Assert.Equal(RaceStatuses.NoWinner, outcome.Finished.Reason);
        var expected = new List<string>();
        if (before[0]) expected.Add(Branch(jobId, 1));
        if (before[1]) expected.Add(Branch(jobId, 2));
        Assert.Equal(expected, outcome.Finished.DiscardedBranches);
        Assert.True(new[] { RaceStatuses.NoChanges, RaceStatuses.NotRun }.SequenceEqual(outcome.Finished.Entries.Select(e => e.Status)),
            "statuses: " + string.Join(" || ", outcome.Finished.Entries.Select(e => $"{e.Status}: {e.Detail}")));
        Assert.NotNull(outcome.Finished.Entries[1].Detail);
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)));
        var written = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.RaceFinished).GetPayload<RaceFinished>();
        Assert.Null(written.Winner);
    }

    [Fact]
    public async Task A_single_passing_contestant_wins_and_the_others_branches_go()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Failing);
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-fail"], buildCommand: NeedsA);
        var loserExisted = await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2));

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-1", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonOnlyPassed, outcome.Finished.Reason);
        Assert.Equal([RaceStatuses.Passed, RaceStatuses.NotRun], outcome.Finished.Entries.Select(e => e.Status));
        Assert.Equal(loserExisted ? new[] { Branch(jobId, 2) } : Array.Empty<string>(), outcome.Finished.DiscardedBranches);
        Assert.True(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)));
    }

    [Fact]
    public async Task A_contestant_that_changes_ci_configuration_unasked_is_out()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Writer("fake-ci", "Jenkinsfile"));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-ci", "fake-a"]);

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-2", Describe(outcome));
        Assert.Equal([RaceStatuses.Tampered, RaceStatuses.Passed], outcome.Finished.Entries.Select(e => e.Status));
        Assert.Contains("Jenkinsfile", outcome.Finished.Entries[0].Detail);
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
    }

    [Fact]
    public async Task The_test_command_is_run_on_each_branch_and_the_loser_is_deleted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Writer("fake-b", "b.txt"));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"], "git cat-file -e HEAD:b.txt");
        Assert.True(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-2", Describe(outcome));
        Assert.Equal([RaceStatuses.FailedTests, RaceStatuses.Passed], outcome.Finished.Entries.Select(e => e.Status));
        Assert.NotNull(outcome.Finished.Entries[0].OutputTail);
        // The winner's test run and the commit it ran on, for the integration to reuse.
        Assert.True(outcome.WinnerVerification?.Passed);
        Assert.Equal(await h.Worktrees.ResolveCommitAsync(repo.Path, Branch(jobId, 2)), outcome.WinnerCommit);
        Assert.Equal([Branch(jobId, 1)], outcome.Finished.DiscardedBranches);
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        Assert.True(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)));
    }

    [Fact]
    public async Task When_every_branch_fails_the_tests_there_is_no_winner_and_the_branches_are_deleted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Writer("fake-b", "b.txt"));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"], "git cat-file -e HEAD:missing.txt");

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Null(outcome.WinnerId);
        Assert.Equal(RaceStatuses.NoWinner, outcome.Finished.Reason);
        Assert.All(outcome.Finished.Entries, e => Assert.Equal(RaceStatuses.FailedTests, e.Status));
        Assert.Equal([Branch(jobId, 1), Branch(jobId, 2)], outcome.Finished.DiscardedBranches);
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)));
    }

    private static FakeWorkerOptions Sized(string name, string file, int lines) =>
        new() { Name = name, FileName = file, Content = string.Concat(Enumerable.Repeat("line\n", lines)) };

    /// <summary>
    /// A test command that logs each run to <paramref name="marker"/>. On the synthetic commit of the repro check (told apart by
    /// its commit subject) it fails when <paramref name="reproducedBy"/> exists: that contestant's tests reproduce the bug.
    /// </summary>
    private static string ReproScript(TempDir dir, string marker, string? reproducedBy)
    {
        var windows = OperatingSystem.IsWindows();
        var script = Path.Combine(dir.Path, windows ? "check.cmd" : "check.sh");
        var lines = windows
            ? new[]
            {
                // The contestants' test runs go in parallel: a run that finds the marker locked by the other retries,
                // or its line is lost and the count comes up short.
                "@echo off", ":mark", $"(echo x>>\"{marker}\") 2>nul || goto mark",
                "git log -1 --format=%%s | findstr /c:\"tests of the fix\" >nul", "if errorlevel 1 exit /b 0",
                reproducedBy is null ? "exit /b 0" : $"if exist {reproducedBy} exit /b 1", "exit /b 0",
            }
            : new[]
            {
                $"echo x >> \"{marker}\"", "git log -1 --format=%s | grep -q \"tests of the fix\" || exit 0",
                reproducedBy is null ? "exit 0" : $"test -e {reproducedBy} && exit 1", "exit 0",
            };
        File.WriteAllLines(script, lines);
        return windows ? $"call \"{script}\"" : $"sh \"{script}\"";
    }

    /// <summary>Each contestant's status and detail, so a failure says why the race came out that way.</summary>
    private static string Describe(RaceOutcome outcome) =>
        $"winner {outcome.WinnerId ?? "none"} ({outcome.Finished.Reason}); "
        + string.Join(" || ", outcome.Finished.Entries.Select(e => $"{e.SubtaskId} {e.Status}: {e.Detail}"));

    private static int Runs(string marker) => File.Exists(marker) ? File.ReadAllLines(marker).Length : 0;

    [Fact]
    public async Task The_repro_of_a_contestant_decides_before_the_size()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var dir = new TempDir("capataz-arb");
        var marker = Path.Combine(dir.Path, "runs.txt");
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.test.txt"), Writer("fake-b", "b.test.txt"));
        // Only race-2's tests fail on the base: its bug is reproduced. Without the repro race-1 would win by the plan's order.
        var (jobId, job, plan, result) = await RunAsync(
            h, repo, ["fake-a", "fake-b"], ReproScript(dir, marker, "b.test.txt"), reproTest: true);

        var outcome = await Arbiter(h, repro: true).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-2", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonRankedByRepro, outcome.Finished.Reason);
        Assert.Equal(RaceArbiter.LayerRepro, outcome.Finished.Layer);
        Assert.Equal([Branch(jobId, 1)], outcome.Finished.DiscardedBranches);
        var written = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.RaceFinished).GetPayload<RaceFinished>();
        Assert.Equal(RaceArbiter.LayerRepro, written.Layer);
    }

    [Fact]
    public async Task The_repro_runs_only_with_two_or_more_passing_contestants()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var dir = new TempDir("capataz-arb");
        var marker = Path.Combine(dir.Path, "runs.txt");
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Failing);
        var (jobId, job, plan, result) = await RunAsync(
            h, repo, ["fake-a", "fake-fail"], ReproScript(dir, marker, null), buildCommand: NeedsA, reproTest: true);

        var outcome = await Arbiter(h, repro: true).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-1", Describe(outcome));
        Assert.Equal(RaceArbiter.LayerOnly, outcome.Finished.Layer);
        // Only the test run of the one that passed: no repro run on the synthetic commit.
        Assert.Equal(1, Runs(marker));
    }

    [Fact]
    public async Task The_repro_does_not_run_when_the_job_is_not_a_bug_fix_or_the_option_is_off()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var dir = new TempDir("capataz-arb");
        var marker = Path.Combine(dir.Path, "runs.txt");
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.test.txt"), Writer("fake-b", "b.test.txt"));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"], ReproScript(dir, marker, null), reproTest: false);

        await Arbiter(h, repro: true).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);
        // Just the test run of each of the two contestants.
        Assert.Equal(2, Runs(marker));

        File.Delete(marker);
        h.Options.Race.ReproPerCandidate = false;
        var (jobId2, job2, plan2, result2) = await RunAsync(h, repo, ["fake-a", "fake-b"], ReproScript(dir, marker, null), reproTest: true);
        File.Delete(marker);
        var o2 = await Arbiter(h, repro: true).JudgeAsync(jobId2, job2, plan2, result2, job2.Prompt, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(Runs(marker) == 2, $"runs: {Runs(marker)}; " + string.Join(" || ", o2.Finished.Entries.Select(e => $"{e.Status}: {e.Detail}")));
    }

    [Fact]
    public async Task The_added_tests_decide_before_the_size()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Sized("fake-a", "a.txt", 1), Sized("fake-b", "b.test.txt", 10));
        // race-1 has the smaller diff but no test; race-2 added one.
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-2", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonRankedByTests, outcome.Finished.Reason);
        Assert.Equal(RaceArbiter.LayerTests, outcome.Finished.Layer);
    }

    [Fact]
    public async Task The_smaller_diff_decides_beyond_the_tolerance_without_calling_the_judge()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Sized("fake-a", "a.txt", 10), Sized("fake-b", "b.txt", 1));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);
        var judge = new FakeTieJudge(_ => null);

        var outcome = await Arbiter(h, tieJudge: judge).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(outcome.WinnerId == "race-2", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonRankedBySize, outcome.Finished.Reason);
        Assert.Equal(RaceArbiter.LayerSize, outcome.Finished.Layer);
        Assert.Empty(judge.Requests);
        Assert.Equal([Branch(jobId, 1)], outcome.Finished.DiscardedBranches);
    }

    [Fact]
    public async Task A_tie_goes_to_the_judge_with_the_candidates_shuffled_and_their_workers_excluded()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Sized("fake-a", "a.txt", 5), Sized("fake-b", "b.txt", 5));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);
        var judge = new FakeTieJudge(r => new RaceTieVerdict("race-2", "codex", "cleaner"));

        // The shuffle swaps the two: [race-1, race-2] becomes [race-2, race-1].
        var outcome = await Arbiter(h, tieJudge: judge, random: new FixedRandom(0))
            .JudgeAsync(jobId, job, plan, result, "Add the files", CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(judge.Requests.Count == 1, Describe(outcome));
        var request = judge.Requests[0];
        Assert.Equal(["race-2", "race-1"], request.Candidates.Select(c => c.Id));
        Assert.Contains("b.txt", request.Candidates[0].Diff);
        Assert.Equal("Add the files", request.Prompt);
        Assert.Equal(["fake-a", "fake-b"], request.ExcludedWorkers.OrderBy(w => w, StringComparer.Ordinal));
        Assert.Equal(repo.Path, request.RepoPath);
        Assert.True(outcome.WinnerId == "race-2", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonRankedByJudge, outcome.Finished.Reason);
        Assert.Equal(RaceArbiter.LayerJudge, outcome.Finished.Layer);
        Assert.Equal([Branch(jobId, 1)], outcome.Finished.DiscardedBranches);
    }

    [Fact]
    public async Task When_the_judge_does_not_decide_the_first_of_the_ranking_wins()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Sized("fake-a", "a.txt", 5), Sized("fake-b", "b.txt", 5));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);
        var judge = new FakeTieJudge(_ => null);

        var outcome = await Arbiter(h, tieJudge: judge).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(judge.Requests.Count == 1, Describe(outcome));
        Assert.True(outcome.WinnerId == "race-1", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonRankedBySize, outcome.Finished.Reason);
        Assert.Equal(RaceArbiter.LayerSize, outcome.Finished.Layer);
        Assert.Equal([Branch(jobId, 2)], outcome.Finished.DiscardedBranches);
    }

    [Fact]
    public async Task Without_the_judge_option_or_the_judge_the_first_of_a_tie_wins()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Sized("fake-a", "a.txt", 5), Sized("fake-b", "b.txt", 5));
        h.Options.Race.UseCritic = false;
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);
        var judge = new FakeTieJudge(_ => new RaceTieVerdict("race-2", "codex", ""));
        var critic = new FakeCritic(_ => new CriticReview(true, "ok", [], "codex", 1));

        var outcome = await Arbiter(h, critic, judge).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        // The per-candidate critic no longer runs before the ranking.
        Assert.Empty(critic.Calls);
        Assert.Empty(judge.Requests);
        Assert.True(outcome.WinnerId == "race-1", Describe(outcome));
        Assert.Equal(RaceArbiter.ReasonRankedBySize, outcome.Finished.Reason);
        Assert.Equal([Branch(jobId, 2)], outcome.Finished.DiscardedBranches);
        // Without a test command nothing was run on the winner.
        Assert.Null(outcome.WinnerVerification);
    }

    private sealed class FakeTieJudge(Func<RaceTieRequest, RaceTieVerdict?> answer) : IRaceTieJudge
    {
        private readonly List<RaceTieRequest> _requests = [];

        public IReadOnlyList<RaceTieRequest> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public Task<RaceTieVerdict?> PickAsync(RaceTieRequest request, CancellationToken ct)
        {
            lock (_requests)
                _requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    /// <summary>Every bounded draw returns <paramref name="value"/> (clamped below the bound).</summary>
    private sealed class FixedRandom(int value) : Random
    {
        public override int Next(int maxValue) => Math.Min(value, Math.Max(0, maxValue - 1));
    }

    private sealed class FakeCritic(Func<CriticRequest, CriticReview?> answer) : IDiffCritic
    {
        private readonly List<CriticRequest> _calls = [];

        public IReadOnlyList<CriticRequest> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            lock (_calls)
                _calls.Add(request);
            return Task.FromResult(answer(request));
        }
    }
}
