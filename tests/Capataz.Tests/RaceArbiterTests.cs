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

    private static RaceArbiter Arbiter(CoreHarness h, IDiffCritic? critic = null)
    {
        var options = Options.Create(h.Options);
        return new RaceArbiter(
            new JobVerifier(new Verifier(h.Worktrees), h.Store, options, h.Paths), h.Worktrees, h.Store, options, critic,
            NullLogger.Instance);
    }

    /// <summary>A contestant whose build fails (the build needs a.txt).</summary>
    private const string NeedsA = "git cat-file -e HEAD:a.txt";

    /// <summary>Runs every contestant to the end, as the job runner does before it asks the arbiter to judge.</summary>
    private static async Task<(string JobId, JobCreated Job, Plan Plan, ScheduleResult Result)> RunAsync(
        CoreHarness h, TempGitRepo repo, string[] workers, string? testCommand = null, string? buildCommand = null)
    {
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand, prompt: "Add the files", configure: j => j with
        {
            AllowedWorkers = workers, TestCommand = testCommand, Race = workers.Length,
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
        Assert.Equal([RaceStatuses.NoChanges, RaceStatuses.NotRun], outcome.Finished.Entries.Select(e => e.Status));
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

        Assert.Equal("race-1", outcome.WinnerId);
        Assert.Equal(RaceArbiter.ReasonOnlyPassed, outcome.Finished.Reason);
        Assert.Equal([RaceStatuses.Passed, RaceStatuses.NotRun], outcome.Finished.Entries.Select(e => e.Status));
        Assert.Equal(loserExisted ? new[] { Branch(jobId, 2) } : Array.Empty<string>(), outcome.Finished.DiscardedBranches);
        Assert.True(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)));
    }

    [Fact]
    public async Task The_test_command_is_run_on_each_branch_and_the_loser_is_deleted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Writer("fake-b", "b.txt"));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"], "git cat-file -e HEAD:b.txt");
        Assert.True(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));

        var outcome = await Arbiter(h).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal("race-2", outcome.WinnerId);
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

    [Fact]
    public async Task The_critic_breaks_the_tie_between_two_passing_contestants()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Writer("fake-b", "b.txt"));
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);
        var critic = new FakeCritic(request => request.Branch == Branch(jobId, 1)
            ? new CriticReview(false, "bad", [new CriticFinding("blocking", "a.txt", "wrong")], "codex", 1)
            : new CriticReview(true, "good", [], "codex", 1));

        var outcome = await Arbiter(h, critic).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal("race-2", outcome.WinnerId);
        Assert.Equal(RaceArbiter.ReasonRankedByCritic, outcome.Finished.Reason);
        Assert.True(outcome.WinnerReview?.Approved);
        Assert.Equal(2, critic.Calls.Count);
        // Each review names the contestant's own worker, so the critic can pick another model family.
        Assert.Contains(critic.Calls, c => c.Branch == Branch(jobId, 1) && c.ExecutedWorker == "fake-a");
        Assert.Contains(critic.Calls, c => c.Branch == Branch(jobId, 2) && c.ExecutedWorker == "fake-b");
        Assert.Contains(critic.Calls, c => c.Branch == Branch(jobId, 1) && c.Diff.Contains("a.txt"));
        Assert.Contains(critic.Calls, c => c.Branch == Branch(jobId, 2) && c.Diff.Contains("b.txt"));
        Assert.False(outcome.Finished.Entries[0].Review?.Approved);
        Assert.Equal([Branch(jobId, 1)], outcome.Finished.DiscardedBranches);
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        var written = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.RaceFinished).GetPayload<RaceFinished>();
        Assert.Equal("race-2", written.Winner);
    }

    [Fact]
    public async Task Without_the_critic_the_first_of_a_tie_wins()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Writer("fake-a", "a.txt"), Writer("fake-b", "b.txt"));
        h.Options.Race.UseCritic = false;
        var (jobId, job, plan, result) = await RunAsync(h, repo, ["fake-a", "fake-b"]);
        var critic = new FakeCritic(_ => new CriticReview(true, "ok", [], "codex", 1));

        var outcome = await Arbiter(h, critic).JudgeAsync(jobId, job, plan, result, job.Prompt, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Empty(critic.Calls);
        Assert.Equal("race-1", outcome.WinnerId);
        Assert.Equal(RaceArbiter.ReasonRankedBySize, outcome.Finished.Reason);
        Assert.Equal([Branch(jobId, 2)], outcome.Finished.DiscardedBranches);
        // Without a test command nothing was run on the winner.
        Assert.Null(outcome.WinnerVerification);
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
