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
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly LeadUsage RoutingUsage = new(new TokenUsage(100, 0, 0, 20, 0), 0.01m, 5, "haiku", true);

    private static Subtask S(string id, string worker) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], [], "done", worker);

    private static RouteDecision Route(string worker, string? model = null, string? effort = null, LeadUsage? usage = null) =>
        new(false, worker, model, effort, false, "reason", "haiku", Usage: usage);

    private static async Task<JobState> FoldAsync(CoreHarness h, string jobId) =>
        JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);

    [Fact]
    public async Task Subtask_that_answers_without_changes_succeeds_without_verification_or_repair()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        // A build command that always fails: it must not run.
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-noop")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["A"], result.Completed);
        Assert.Empty(h.Repair.Calls);

        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.DoesNotContain(events, e => e.Type is EventTypes.ChangesCommitted or EventTypes.VerifyStarted);
        var completed = events.Single(e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>();
        Assert.Equal(new TaskCompleted(true, false, WorkerFailures.NoChangesWarning, true), completed);
        var task = TaskProjection.Fold(events)!;
        Assert.Equal(CapatazTaskStatus.Approved, task.Status);
        Assert.True(task.NoChanges);
    }

    [Theory]
    [InlineData("", 0, "Worker finished without changing any file.")]
    [InlineData("It broke.", 1, "Worker exited with code 1 without changing any file.")]
    public async Task Subtask_without_an_answer_or_with_an_error_still_fails_and_is_repaired(string answer, int exitCode, string reason)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-bad", MakeChanges = false, FinalMessage = answer, ExitCode = exitCode });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-bad")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(RepairKind.SubtaskNoChanges, Assert.Single(h.Repair.Calls).Kind);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.Equal(reason, events.Single(e => e.Type == EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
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
    public async Task Job_that_changes_nothing_completes_with_the_answer_and_skips_integration_and_test(string? testCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var escalator = new RecordingEscalator();
        var runner = h.CreateJobRunner(new FakeLead(), escalator: escalator);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake-noop"], SkipPlan = true, EscalateOnFailure = true, TestCommand = testCommand,
            Decision = Route("fake-noop", usage: RoutingUsage),
        });

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var state = await FoldAsync(h, jobId);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.True(state.NoChanges);
        Assert.False(state.Unverified);
        Assert.Equal("Nothing to do.", state.Answer);
        Assert.Equal(WorkerFailures.NoChangesWarning, state.Warning);
        Assert.True(Assert.Single(state.Subtasks).NoChanges);
        Assert.Null(state.IntegrationBranch);
        Assert.Equal("fake-noop", state.Decision!.Worker);
        // The routing call is counted with the lead.
        Assert.Equal(0.01m, state.LeadCostUsd);
        Assert.Equal(0.01m, state.CostByRole.Lead);
        Assert.Equal(new TokenUsage(110, 0, 0, 25, 0), state.Tokens);

        Assert.Empty(h.Repair.Calls);
        Assert.Equal(0, escalator.Calls);
        Assert.DoesNotContain(await h.Store.ReadJobAsync(jobId), e =>
            e.Type is JobEventTypes.IntegrationStarted or JobEventTypes.JobVerifyStarted);
    }

    [Fact]
    public async Task Job_with_some_changes_is_integrated_as_usual()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = h.CreateJobRunner(new FakeLead());
        var (jobId, job) = await h.CreateJobAsync(repo);
        var plan = new Plan([S("A", "fake"), S("B", "fake-noop")]);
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
    public async Task Job_that_changed_nothing_is_continued_like_a_question()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = h.CreateJobRunner(new FakeLead());
        JobCreated NoPlan(JobCreated j) => j with { AllowedWorkers = ["fake-noop"], SkipPlan = true };
        var (firstId, first) = await h.CreateJobAsync(repo, prompt: "Rename the thing", configure: NoPlan);
        await runner.RunAsync(firstId, first, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Then do it", configure: j => NoPlan(j) with { ContinuesFrom = firstId });
        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        var prompt = (await h.SubtaskEventsAsync(jobId, "main"))
            .Single(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.Contains("### Earlier request (no file was changed)\nRename the thing", prompt);
        Assert.Contains("Nothing to do.", prompt);
        Assert.DoesNotContain("already applied on this base", prompt);
    }

    [Theory]
    [InlineData("fake", "opus", "high")]
    [InlineData("other", null, null)]
    public async Task Decision_settings_apply_only_to_the_chosen_worker(string chosen, string? model, string? effort)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { Decision = Route(chosen, "opus", "high") });

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake")]), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        var task = TaskProjection.Fold(await h.SubtaskEventsAsync(jobId, "A"))!;
        Assert.Equal((model, effort), (task.Model, task.Effort));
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
            repo.Path, "Explain it", null, null, [worker.Name], "HEAD", repo.InitialCommit, false, SkipPlan: true,
            Decision: Route(worker.Name, "sonnet", "low")));

        var deadline = DateTime.UtcNow + TestTimeout;
        var state = created;
        while (!state.IsTerminal && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            state = (await jobs.GetAsync(created.Id))!;
        }

        Assert.True(state.Status == JobStatus.Completed, state.Reason);
        Assert.Equal(new WorkerSettings("sonnet", "low"), worker.Settings);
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
