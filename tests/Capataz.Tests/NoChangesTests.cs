using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// A change that answers without changing any file succeeds as it is; and the routing decision's model and effort
/// reach the worker.
/// </summary>
public class NoChangesTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;
    private static readonly LeadUsage RoutingUsage = new(new TokenUsage(100, 0, 0, 20, 0), 0.01m, 5, "haiku", true);

    private static Subtask S(string id, string worker) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], [], "done", worker);

    private static RouteDecision Route(string worker, string? model = null, string? effort = null, LeadUsage? usage = null) =>
        new(false, worker, model, effort, false, "reason", "haiku", Usage: usage);

    private static async Task<JobState> FoldAsync(CoreHarness h, string jobId) =>
        JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Subtask_that_answers_without_changes_fails_and_is_repaired()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        // A build command that always fails: it must not run.
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-noop")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(RepairKind.SubtaskNoChanges, Assert.Single(h.Repair.Calls).Kind);

        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.DoesNotContain(events, e => e.Type is EventTypes.ChangesCommitted or EventTypes.VerifyStarted or EventTypes.TaskCompleted);
        var failed = events.Single(e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>();
        Assert.Equal("Worker finished without changing any file: Nothing to do.", failed.Reason);
        Assert.Equal(CapatazTaskStatus.Failed, TaskProjection.Fold(events)!.Status);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Subtask_that_says_why_it_changed_nothing_succeeds_without_a_repair()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions
            {
                Name = "fake-explains", MakeChanges = false,
                FinalMessage = "The loop detector compares the tool input.\n\nSTATUS: no_change - the request was a question",
            });
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-explains")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded);
        Assert.Empty(h.Repair.Calls);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.DoesNotContain(events, e => e.Type is EventTypes.TaskFailed or EventTypes.VerifyStarted);
        var completed = events.Single(e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>();
        Assert.True(completed.NoChanges);
        Assert.Equal($"{WorkerFailures.NoChangesWarning}: the request was a question", completed.Warning);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_run_that_failed_without_changes_fails_with_its_own_reason()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-broke", MakeChanges = false, FailureReason = "the provider dropped the stream" });
        var (jobId, job) = await h.CreateJobAsync(repo);

        await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-broke")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.Equal("the provider dropped the stream", events.First(e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
    }

    [Fact]
    public async Task A_denied_permission_fails_the_subtask_even_with_files_changed_and_is_repaired()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-denied", FailureReason = "permission check failed for rg x" });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-denied")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(RepairKind.SubtaskNoChanges, Assert.Single(h.Repair.Calls).Kind);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.DoesNotContain(events, e => e.Type is EventTypes.ChangesCommitted or EventTypes.VerifyStarted);
        Assert.Equal("worker_denied: permission check failed for rg x",
            events.Single(e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("exit 1")]
    public async Task Job_that_changes_nothing_fails_after_the_repair_and_skips_integration_and_test(string? testCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = h.CreateJobRunner(new FakeLead(), escalator: new RecordingEscalator());
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake-noop"], SkipPlan = true, EscalateOnFailure = true, TestCommand = testCommand,
            Decision = Route("fake-noop", usage: RoutingUsage),
        });

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.False(state.NoChanges);
        Assert.Null(state.IntegrationBranch);
        Assert.Equal("fake-noop", state.Decision!.Worker);
        // The routing call is counted with the lead.
        Assert.Equal(0.01m, state.LeadCostUsd);
        Assert.Equal(0.01m, state.CostByRole.Lead);

        Assert.Equal(RepairKind.SubtaskNoChanges, Assert.Single(h.Repair.Calls).Kind);
        Assert.DoesNotContain(await h.Store.ReadJobAsync(jobId), e =>
            e.Type is JobEventTypes.IntegrationStarted or JobEventTypes.JobVerifyStarted);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Job_whose_repair_finds_nothing_to_change_completes_without_integration()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Repair.Handler = _ => new RepairOutcome(true, null, 1, 0, [], null, 0m, 0m, null, LastReason: "already done", NoChanges: true);
        var runner = h.CreateJobRunner(new FakeLead());
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake-noop"], SkipPlan = true });

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.True(state.Status == JobStatus.Completed, state.Reason);
        Assert.True(state.NoChanges);
        Assert.Null(state.IntegrationBranch);
        Assert.Equal($"{WorkerFailures.NoChangesWarning}: already done", Assert.Single(state.Subtasks).Warning);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Job_done_outside_the_repository_completes_unverified_with_the_report_of_the_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions
        {
            Name = "fake-outside", MakeChanges = false, FinalMessage = "Added one; two were there.\n\nSTATUS: done_outside - added one movie",
        });
        var runner = h.CreateJobRunner(new FakeLead());
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake-outside"], SkipPlan = true, TestCommand = "exit 1" });

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.True(state.Status == JobStatus.Completed, state.Reason);
        Assert.Equal((true, true, true), (state.NoChanges, state.DoneOutside, state.Unverified));
        Assert.Null(state.IntegrationBranch);
        Assert.Equal("Added one; two were there.", state.Answer);
        Assert.Empty(h.Repair.Calls);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Job_with_some_changes_is_integrated_as_usual()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-b", FileName = "B.txt" });
        var runner = h.CreateJobRunner(new FakeLead());
        var (jobId, job) = await h.CreateJobAsync(repo);
        var plan = new Plan([S("A", "fake"), S("B", "fake-b")]);
        await h.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), new EventScope(jobId, null));

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None, new JobResume(plan, [])).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.True(state.Status == JobStatus.Completed, state.Reason);
        Assert.False(state.NoChanges);
        Assert.True(state.Unverified);
        Assert.Null(state.Answer);
        Assert.NotNull(state.IntegrationBranch);
    }

    [Fact]
    public async Task Question_that_changed_nothing_is_continued_with_its_answer()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = h.CreateJobRunner(new FakeLead());
        JobCreated NoPlan(JobCreated j) => j with { AllowedWorkers = ["fake-noop"], SkipPlan = true };
        var (firstId, first) = await h.CreateJobAsync(repo, prompt: "Rename the thing", configure: j => NoPlan(j) with { Question = true });
        await runner.RunAsync(firstId, first, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Then do it", configure: j => NoPlan(j) with { ContinuesFrom = firstId });
        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var prompt = (await h.SubtaskEventsAsync(jobId, "main"))
            .Single(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.Contains("### Earlier question\nRename the thing", prompt);
        Assert.Contains("Nothing to do.", prompt);
        Assert.DoesNotContain("already applied on this base", prompt);
    }

    [Fact]
    public async Task Decision_settings_reach_the_worker()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var worker = new SettingsWorker();
        using var factory = new CapatazFactory();
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IWorker>(worker)));
        var jobs = host.Services.GetRequiredService<JobService>();

        var created = await jobs.CreateFromAsync(new JobCreated(
            repo.Path, "Explain it", null, null, [worker.Name], "HEAD", repo.InitialCommit, false, SkipPlan: true, Question: true,
            Decision: Route(worker.Name, "sonnet", "low")));

        var deadline = DateTime.UtcNow + TestTimeout;
        var state = created;
        while (!state.IsTerminal && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            state = (await jobs.GetAsync(created.Id))!;
        }

        Assert.True(state.Status == JobStatus.Completed, state.Reason);
        Assert.Equal(new WorkerSettings("sonnet", "low"), worker.Settings! with { Steering = null });
    }

    private sealed class SettingsWorker : IWorker
    {
        public string Name => "fake-settings";
        public WorkerSettings? Settings { get; private set; }

        public Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Settings = settings;
            return Task.FromResult(new WorkerResult(0, null, "Nothing to change.", false, false, TimeSpan.Zero));
        }
    }

    private sealed class RecordingEscalator : IJobEscalator
    {
        public int Calls { get; private set; }

        public Task<string?> EscalateAsync(
            string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<string?>(null);
        }
    }
}
