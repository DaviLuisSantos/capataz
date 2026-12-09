using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WaveReviewTests
{
    private const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    [Fact]
    public async Task Review_without_blocking_findings_lets_the_subtask_through()
    {
        var run = await RunAsync(_ => Review(("warning", "a.cs", "meh")));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Empty(run.Repair.Calls);
        Assert.Equal(2, run.Critic.Requests.Count);
        var review = run.Reviews.First(r => r.SubtaskId == "s1");
        Assert.Equal(0, review.Blocking);
        Assert.False(review.Repaired);
    }

    [Fact]
    public async Task Review_gets_the_subtask_as_its_prompt_not_the_whole_request()
    {
        var run = await RunAsync(_ => Review());

        var request = run.Critic.Requests.First(r => r.Branch!.EndsWith("/s1"));
        Assert.Contains("Title s1", request.Prompt);
        Assert.Contains("Do it s1", request.Prompt);
        Assert.Contains("done s1", request.Prompt);
        Assert.DoesNotContain("Corrigir o bug", request.Prompt);
        Assert.Equal("a", request.ExecutedWorker);
        Assert.False(string.IsNullOrWhiteSpace(request.Diff));
    }

    [Fact]
    public async Task Blocking_finding_repairs_the_subtask_on_its_own_branch()
    {
        var run = await RunAsync(
            r => r.Branch!.EndsWith("/s1") ? Review(("blocking", "src/A.cs", "null deref")) : Review(),
            repair: r => FakeRepairEngine.Success("c0ffee"));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        var call = Assert.Single(run.Repair.Calls);
        Assert.Equal("s1", call.SubtaskId);
        Assert.Equal(RepairKind.CriticFeedback, call.Kind);
        Assert.Equal(JobScheduler.BranchName(run.JobId, "s1"), call.Branch);
        Assert.Equal(run.BaseCommit, call.BaseCommit);
        Assert.Contains("[blocking] src/A.cs: null deref", call.FailureOutputTail);
        var review = run.Reviews.First(r => r.SubtaskId == "s1");
        Assert.Equal(1, review.Blocking);
        Assert.True(review.Repaired);
    }

    [Fact]
    public async Task Repair_that_fails_fails_the_subtask_with_needs_human()
    {
        var run = await RunAsync(
            r => r.Branch!.EndsWith("/s1") ? Review(("blocking", "src/A.cs", "null deref")) : Review(),
            repair: _ => FakeRepairEngine.Failure());

        Assert.False(run.Result.Succeeded);
        Assert.Contains("s1", run.Result.FailureReason);
        Assert.Contains(JobScheduler.NeedsHuman, run.Result.FailureReason);
        Assert.Single(run.Repair.Calls);
        var review = run.Reviews.First(r => r.SubtaskId == "s1");
        Assert.Equal(1, review.Blocking);
        Assert.False(review.Repaired);
        // The dependent is not released.
        Assert.DoesNotContain("s2", run.Result.Completed);
    }

    [Fact]
    public async Task Review_that_gives_nothing_does_not_block()
    {
        var run = await RunAsync(_ => null);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Empty(run.Repair.Calls);
        Assert.All(run.Reviews, r => Assert.NotNull(r.Reason));
    }

    [Fact]
    public async Task Critic_that_throws_does_not_block()
    {
        var run = await RunAsync(_ => throw new InvalidOperationException("critic broke"));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Empty(run.Repair.Calls);
    }

    [Fact]
    public async Task Disabled_review_does_not_run()
    {
        var run = await RunAsync(_ => Review(("blocking", "a.cs", "x")), enabled: false);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Empty(run.Critic.Requests);
        Assert.Empty(run.Reviews);
        Assert.Empty(run.Repair.Calls);
    }

    [Fact]
    public async Task Plan_with_one_subtask_is_not_reviewed()
    {
        var run = await RunAsync(_ => Review(("blocking", "a.cs", "x")), subtasks: 1);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Empty(run.Critic.Requests);
        Assert.Empty(run.Reviews);
    }

    [Fact]
    public async Task Question_job_is_not_reviewed()
    {
        var run = await RunAsync(_ => Review(("blocking", "a.cs", "x")), question: true);

        Assert.Empty(run.Critic.Requests);
        Assert.Empty(run.Reviews);
    }

    private static CriticReview Review(params (string Severity, string File, string Message)[] findings) =>
        new(findings.All(f => f.Severity != "blocking"), "summary",
            [.. findings.Select(f => new CriticFinding(f.Severity, f.File, f.Message))], "fake-critic", 1);

    private sealed record Run(
        ScheduleResult Result, FakeCritic Critic, FakeRepairEngine Repair, IReadOnlyList<WaveReviewed> Reviews,
        string JobId, string BaseCommit);

    private static async Task<Run> RunAsync(
        Func<CriticRequest, CriticReview?> review, Func<RepairRequest, RepairOutcome>? repair = null, bool enabled = true,
        int subtasks = 2, bool question = false)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.WaveReview.Enabled = enabled;
        h.Repair.Handler = repair;
        var options = Microsoft.Extensions.Options.Options.Create(h.Options);
        var registry = new WorkerRegistry([(IWorker)new FakeWorker(new FakeWorkerOptions { Name = "a" })]);
        var catalog = new WorkerCatalog(registry, options);
        var runner = new BranchRunner(repo);
        var critic = new FakeCritic(review);
        var scheduler = new JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, catalog,
            worktrees: h.Worktrees, options: options, waveCritic: critic);

        // s2 depends on s1, so the branches are made one after the other.
        var plan = new Plan(Enumerable.Range(1, subtasks)
            .Select(i => new Subtask($"s{i}", $"Title s{i}", $"Do it s{i}", [], i == 1 ? [] : ["s1"], $"done s{i}", "a"))
            .ToList());
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Corrigir o bug", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = ["a"],
            Question = question,
        });

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        var reviews = (await h.Store.ReadJobAsync(jobId))
            .Where(e => e.Type == JobEventTypes.WaveReviewed)
            .Select(e => e.GetPayload<WaveReviewed>())
            .ToList();
        return new Run(result, critic, h.Repair, reviews, jobId, repo.InitialCommit);
    }

    private sealed class FakeCritic(Func<CriticRequest, CriticReview?> review) : IDiffCritic
    {
        private readonly List<CriticRequest> _requests = [];

        public IReadOnlyList<CriticRequest> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            lock (_requests)
                _requests.Add(request);
            return Task.FromResult(review(request));
        }
    }

    /// <summary>Succeeds at once and leaves the subtask's branch behind with one commit that differs from the base.</summary>
    private sealed class BranchRunner(TempGitRepo repo) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var sha = (await repo.Git.RunCheckedAsync(repo.Path,
                ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false",
                 "commit-tree", EmptyTree, "-p", request.BaseCommit, "-m", request.Subtask.Id], ct)).Trim();
            await repo.Git.RunCheckedAsync(repo.Path, ["branch", "-f", request.Branch, sha], ct);
            return new SubtaskOutcome(request.Subtask.Id, "t", true, null, sha);
        }
    }
}
