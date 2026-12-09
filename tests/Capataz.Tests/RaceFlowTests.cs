using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The whole race through the job runner: plan, contestants, arbiter, integration of the winner.</summary>
public class RaceFlowTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static readonly string[] Workers = ["fake-a", "fake-b", "fake-c"];

    private static string Branch(string jobId, int i) => JobScheduler.BranchName(jobId, RaceRoster.SubtaskId(i));

    private static async Task<CoreHarness> HarnessAsync(params FakeWorkerOptions[] workers)
    {
        var h = await CoreHarness.CreateAsync(3, workers.Length > 0 ? workers : CoreHarness.RaceWorkers());
        h.SetModelFamilies(Workers);
        return h;
    }

    private static Task<(string JobId, JobCreated Job)> CreateRaceAsync(
        CoreHarness h, TempGitRepo repo, string? testCommand = null, string? buildCommand = null,
        Func<JobCreated, JobCreated>? configure = null) =>
        h.CreateJobAsync(repo, buildCommand, prompt: "Add the files", configure: j =>
        {
            var job = j with { AllowedWorkers = Workers, TestCommand = testCommand, Race = Workers.Length };
            return configure is null ? job : configure(job);
        });

    private static async Task<JobState> FoldAsync(CoreHarness h, string jobId) =>
        JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);

    [Fact]
    public async Task The_winner_is_integrated_and_the_losers_branches_are_deleted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();
        var (jobId, job) = await CreateRaceAsync(h, repo);
        var critic = new FakeCritic(request => request.Branch == Branch(jobId, 2)
            ? new CriticReview(true, "good", [], "codex", 1)
            : new CriticReview(false, "bad", [new CriticFinding("blocking", "x.txt", "wrong")], "codex", 1));
        var lead = new FakeLead();

        await h.CreateJobRunner(lead, critic: critic)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(0, lead.Calls);
        Assert.Equal(3, state.RaceSize);
        Assert.Equal("race-2", state.Race?.Winner);

        var events = await h.JobStreamEventsAsync(jobId);
        var plan = events.Single(e => e.Type == JobEventTypes.PlanCreated).GetPayload<PlanCreated>().Plan;
        Assert.Equal(["race-1", "race-2", "race-3"], plan.Subtasks.Select(s => s.Id));
        Assert.Equal(Workers, plan.Subtasks.Select(s => s.Worker));
        var started = events.Single(e => e.Type == JobEventTypes.RaceStarted).GetPayload<RaceStarted>();
        Assert.Equal(["family-fake-a", "family-fake-b", "family-fake-c"], started.Contestants.Select(c => c.Family));

        // The critic reviewed each contestant once; the winner's review is reused, not asked for again.
        Assert.Equal(3, critic.Calls.Count);
        Assert.True(state.ReviewResult?.Approved);
        Assert.Single(events, e => e.Type == JobEventTypes.CriticFinished);

        var completed = events.Single(e => e.Type == JobEventTypes.JobCompleted).GetPayload<JobCompleted>();
        Assert.Equal(["race-2"], completed.CompletedSubtasks);
        Assert.Equal([Branch(jobId, 2)], completed.Branches);
        Assert.NotNull(state.IntegrationCommit);
        var diff = await h.Worktrees.DiffAsync(repo.Path, repo.InitialCommit, state.IntegrationCommit!);
        Assert.Contains("b.txt", diff);
        Assert.DoesNotContain("a.txt", diff);
        Assert.DoesNotContain("c.txt", diff);

        Assert.True(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 2)));
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 1)));
        Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, 3)));
        Assert.Equal([Branch(jobId, 1), Branch(jobId, 3)], state.Race!.DiscardedBranches.OrderBy(b => b, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Without_an_approved_contestant_the_job_fails_without_escalating_and_deletes_the_branches()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();
        var (jobId, job) = await CreateRaceAsync(h, repo, testCommand: "git cat-file -e HEAD:missing.txt",
            configure: j => j with { SkipPlan = true, EscalateOnFailure = true });
        var escalator = new RecordingEscalator();
        var critic = new FakeCritic(_ => new CriticReview(true, "ok", [], "codex", 1));

        await h.CreateJobRunner(new FakeLead(), escalator: escalator, critic: critic)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(RaceStatuses.NoWinner, state.FailureKind);
        var failed = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.JobFailed).GetPayload<JobFailed>();
        Assert.StartsWith("race: nenhum competidor passou: ", failed.Reason);
        Assert.Contains(RaceStatuses.FailedTests, failed.Reason);
        Assert.Equal(0, escalator.Calls);
        Assert.Empty(critic.Calls);
        Assert.Null(state.IntegrationBranch);

        Assert.Null(state.Race?.Winner);
        Assert.All(state.Race!.Entries, e => Assert.Equal(RaceStatuses.FailedTests, e.Status));
        Assert.Equal(
            [Branch(jobId, 1), Branch(jobId, 2), Branch(jobId, 3)], state.Race.DiscardedBranches.OrderBy(b => b, StringComparer.Ordinal));
        for (var i = 1; i <= 3; i++)
            Assert.False(await h.Worktrees.BranchExistsAsync(repo.Path, Branch(jobId, i)));
    }

    [Fact]
    public async Task A_contestant_whose_build_fails_is_not_repaired_and_does_not_win()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // The build needs b.txt: fake-a fails it, fake-b and fake-c (which also writes b.txt) pass.
        await using var h = await HarnessAsync(
            new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" },
            new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" },
            new FakeWorkerOptions { Name = "fake-c", FileName = "b.txt", Content = "Written by fake-c.\n" });
        var (jobId, job) = await CreateRaceAsync(h, repo, buildCommand: "git cat-file -e HEAD:b.txt");
        var critic = new FakeCritic(_ => new CriticReview(true, "ok", [], "codex", 1));

        await h.CreateJobRunner(new FakeLead(), critic: critic)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Empty(h.Repair.Calls);
        Assert.NotNull(state.Race);
        Assert.True(state.Race.Winner is "race-2" or "race-3", $"winner: {state.Race.Winner}");
        var first = state.Race.Entries.Single(e => e.SubtaskId == "race-1");
        Assert.NotEqual(RaceStatuses.Passed, first.Status);
        Assert.NotNull(first.Detail);
        Assert.Equal(2, critic.Calls.Count);
        Assert.NotNull(state.IntegrationCommit);
        var diff = await h.Worktrees.DiffAsync(repo.Path, repo.InitialCommit, state.IntegrationCommit!);
        Assert.Contains("b.txt", diff);
        Assert.DoesNotContain("a.txt", diff);
    }

    [Fact]
    public async Task A_resumed_race_keeps_its_plan_and_the_contestant_that_finished()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync();
        var (jobId, job) = await CreateRaceAsync(h, repo);
        var plan = RaceRoster.Plan(job.Prompt, Workers);
        await h.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), new EventScope(jobId, null));
        // The first contestant finished before the interruption.
        var before = await h.Scheduler.RunAsync(jobId, plan with { Subtasks = [plan.Subtasks[0]] }, job, 60, CancellationToken.None)
            .WaitAsync(TestTimeout);
        Assert.True(before.Succeeded);
        var critic = new FakeCritic(request => request.Branch == Branch(jobId, 1)
            ? new CriticReview(true, "good", [], "codex", 1)
            : new CriticReview(false, "bad", [new CriticFinding("blocking", "x.txt", "wrong")], "codex", 1));
        var lead = new FakeLead();

        await h.CreateJobRunner(lead, critic: critic)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None, new JobResume(plan, ["race-1"]))
            .WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(0, lead.Calls);
        var events = await h.JobStreamEventsAsync(jobId);
        Assert.Single(events, e => e.Type == JobEventTypes.PlanCreated);
        Assert.Single(await h.SubtaskEventsAsync(jobId, "race-1"), e => e.Type == EventTypes.TaskCreated);
        Assert.Single(await h.SubtaskEventsAsync(jobId, "race-2"), e => e.Type == EventTypes.TaskCreated);
        Assert.Equal(3, state.Race?.Entries.Count);
        Assert.Equal("race-1", state.Race?.Winner);
        var diff = await h.Worktrees.DiffAsync(repo.Path, repo.InitialCommit, state.IntegrationCommit!);
        Assert.Contains("a.txt", diff);
        Assert.DoesNotContain("b.txt", diff);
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

    private sealed class RecordingEscalator : IJobEscalator
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<string?> EscalateAsync(
            string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<string?>(null);
        }
    }
}
