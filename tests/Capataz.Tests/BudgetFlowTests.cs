using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The budget guard wired into the scheduler, the job runner and the task service (real guard, real store).</summary>
public class BudgetFlowTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    private static readonly FakeWorkerOptions Paid = new() { Name = "fake-paid", FileName = "paid.txt" };

    private static Subtask S(string id, string worker, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", worker);

    private static async Task<CoreHarness> HarnessAsync(Action<BudgetOptions> configure)
    {
        var h = await CoreHarness.CreateAsync(2, Paid);
        h.Options.Budget.MoneyWorkers = ["fake-paid"];
        h.Options.Budget.SubscriptionWorkers = ["fake"];
        configure(h.Options.Budget);
        return h;
    }

    /// <summary>Money already spent this month by the paid worker, written by some other job.</summary>
    private static async Task SeedMoneySpentAsync(CoreHarness h, decimal costUsd)
    {
        var scope = new EventScope("seed-job", "seed-task");
        await h.Store.AppendAsync("seed-task", EventTypes.WorkerStarted, new WorkerStarted("fake-paid"), scope);
        await h.Store.AppendAsync("seed-task", EventTypes.WorkerFinished,
            new WorkerFinished(0, new TokenUsage(10, 0, 0, 10, 0), 100, false, false, null, costUsd), scope);
    }

    private static Task SeedClaudeCallAsync(CoreHarness h) =>
        h.Store.AppendAsync("seed-job", JobEventTypes.PlanCreated,
            new PlanCreated(1, new Plan([]), [], [UsageEnv.Lead(1, 1, 0m, 1)]), new EventScope("seed-job", null));

    private static async Task<(string JobId, JobCreated Job)> CreateJobAsync(
        CoreHarness h, TempGitRepo repo, string[] allowed, bool forceClaude = false)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(repo.Path, "Build the thing", null, null, allowed, "HEAD", repo.InitialCommit, false, forceClaude);
        await h.Store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));
        return (jobId, job);
    }

    private static JobRunner RunnerFor(CoreHarness h, FakeLead lead, FakeLead? fallback = null) =>
        h.CreateJobRunner(lead, fallback);

    private static async Task<JobState> FoldAsync(CoreHarness h, string jobId) =>
        JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);

    [Fact]
    public async Task Exceeded_money_limit_swaps_the_paid_worker_for_a_subscription_one()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.MonthlyMoneyUsd = 1m);
        await SeedMoneySpentAsync(h, 1m);
        var (jobId, job) = await CreateJobAsync(h, repo, ["fake-paid", "fake"]);

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-paid")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        var events = await h.JobStreamEventsAsync(jobId);
        Assert.Equal("fake", events.Single(e => e.Type == JobEventTypes.SubtaskScheduled).GetPayload<SubtaskScheduled>().Worker);
        var blocked = events.Single(e => e.Type == JobEventTypes.BudgetBlocked).GetPayload<BudgetBlocked>();
        Assert.Equal(("money", "swapped", "fake-paid", "fake"), (blocked.Kind, blocked.Action, blocked.FromWorker, blocked.ToWorker));
    }

    [Fact]
    public async Task Exceeded_money_limit_without_an_alternative_fails_the_job_with_budget_exceeded()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.MonthlyMoneyUsd = 1m);
        await SeedMoneySpentAsync(h, 2m);
        var (jobId, job) = await CreateJobAsync(h, repo, ["fake-paid"]);
        var lead = new FakeLead().Enqueue(new Plan([S("A", "fake-paid"), S("B", "fake-paid", "A")]));

        await RunnerFor(h, lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal("budget_exceeded", state.FailureKind);
        Assert.Contains("budget_exceeded", state.Reason);
        var events = await h.JobStreamEventsAsync(jobId);
        Assert.Equal("refused", events.Single(e => e.Type == JobEventTypes.BudgetBlocked).GetPayload<BudgetBlocked>().Action);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.SubtaskScheduled);
        Assert.All(state.Subtasks, s => Assert.Equal(SubtaskStatus.Skipped, s.Status));
    }

    [Fact]
    public async Task Claude_call_limit_blocks_the_lead()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.ClaudeCallsPerDay = 1);
        await SeedClaudeCallAsync(h);
        var (jobId, job) = await CreateJobAsync(h, repo, ["fake"]);
        var lead = new FakeLead().Enqueue(new Plan([S("A", "fake")]));

        await RunnerFor(h, lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(0, lead.Calls);
        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal("budget_exceeded", state.FailureKind);
        var blocked = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.BudgetBlocked).GetPayload<BudgetBlocked>();
        Assert.Equal(("claude_day", "refused"), (blocked.Kind, blocked.Action));
    }

    [Fact]
    public async Task A_refused_claude_call_plans_with_the_reserve_lead_when_there_is_one()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.ClaudeCallsPerDay = 1);
        await SeedClaudeCallAsync(h);
        var (jobId, job) = await CreateJobAsync(h, repo, ["fake"]);
        var lead = new FakeLead().Enqueue(new Plan([S("A", "fake")]));
        var reserve = new FakeLead("codex").Enqueue(new Plan([S("A", "fake")]));

        await RunnerFor(h, lead, reserve).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(0, lead.Calls);
        var request = Assert.Single(reserve.Requests);
        Assert.Null(request.Model); // the reserve lead picks its own model
        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        var events = await h.JobStreamEventsAsync(jobId);
        Assert.Equal("codex", events.Single(e => e.Type == JobEventTypes.PlanRequested).GetPayload<PlanRequested>().Lead);
        var blocked = events.Single(e => e.Type == JobEventTypes.BudgetBlocked).GetPayload<BudgetBlocked>();
        Assert.Equal(("claude_day", "refused"), (blocked.Kind, blocked.Action));
    }

    [Fact]
    public async Task Force_claude_lets_the_lead_run_past_the_limit()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.ClaudeCallsPerDay = 1);
        await SeedClaudeCallAsync(h);
        var (jobId, job) = await CreateJobAsync(h, repo, ["fake"], forceClaude: true);
        var lead = new FakeLead().Enqueue(new Plan([S("A", "fake")]));

        await RunnerFor(h, lead).RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(1, lead.Calls);
        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.True(state.ForceClaude);
        Assert.DoesNotContain(await h.JobStreamEventsAsync(jobId), e => e.Type == JobEventTypes.BudgetBlocked);
    }

    [Fact]
    public async Task Force_claude_does_not_lift_the_money_limit()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.MonthlyMoneyUsd = 1m);
        await SeedMoneySpentAsync(h, 1m);
        var (jobId, job) = await CreateJobAsync(h, repo, ["fake-paid"], forceClaude: true);

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-paid")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal("budget_exceeded", result.FailureKind);
    }

    [Fact]
    public async Task Standalone_task_with_an_exhausted_money_budget_is_refused()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await HarnessAsync(b => b.MonthlyMoneyUsd = 1m);
        await SeedMoneySpentAsync(h, 1m);

        var ex = await Assert.ThrowsAsync<TaskValidationException>(() => h.Tasks.CreateAsync(
            new CreateTaskRequest(repo.Path, "Do it", "fake-paid", "git status", 60, null)));
        Assert.Contains("budget_exceeded", ex.Errors.Single().Value.Single());

        // A subscription worker is not gated.
        var ok = await h.Tasks.CreateAsync(new CreateTaskRequest(repo.Path, "Do it", "fake", "git status", 60, null));
        Assert.NotNull(ok.Id);
    }
}
