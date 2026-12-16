using System.Net;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// Resuming more than interrupted jobs: a cancelled job (and one that ran out of credit or needs a human) runs again in
/// the same job, keeping the subtasks that already succeeded; executing a plan may swap the planned workers.
/// </summary>
public sealed class ResumeWideTests : IAsyncLifetime
{
    private const string PassingBuild = "git cat-file -e HEAD:README.md";

    private readonly CapatazFactory _factory = new();
    private readonly GateWorker _gate = new();
    private WebApplicationFactory<Program>? _host;
    private HttpClient _client = null!;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton<IWorker>(_gate)));
        _client = _host.CreateClient();
    }

    public Task DisposeAsync()
    {
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>"fake-gate": its first run waits until it is cancelled; every later run writes gate.txt.</summary>
    private sealed class GateWorker : IWorker
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string Name => "fake-gate";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new WorkerResult(-1, null, null, TimedOut: false, Cancelled: true, TimeSpan.Zero);
                }
            }
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "gate.txt"), "through the gate\n", CancellationToken.None)
                .ConfigureAwait(false);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Wrote gate.txt.", false, false, TimeSpan.Zero, 0m);
        }
    }

    private static Subtask S(string id, string worker, params string[] dependsOn) =>
        new(id, $"Subtask {id}", $"Do {id}", [$"{id}.txt"], dependsOn, $"{id} exists", worker);

    private JobService Service => _host!.Services.GetRequiredService<JobService>();

    private async Task<List<TaskEvent>> EventsAsync(string jobId) =>
        [.. (await _host!.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId)).Where(e => e.TaskId == jobId)];

    [Fact]
    public async Task A_cancelled_job_resumes_in_the_same_job_and_keeps_its_finished_subtasks()
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a"), S("B", "fake-gate", "A")], "A plan"));
        var created = await _client.CreateJobAsync(new
        {
            repoPath = _repo.Path,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a", "fake-gate" },
        });
        // B only starts once A has succeeded.
        await _client.WaitForJobAsync(created.Id, _ => _gate.Calls > 0);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsync($"/jobs/{created.Id}/cancel", null)).StatusCode);
        var cancelled = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);

        var resumed = await Service.ResumeAsync(created.Id);

        Assert.Equal(JobResumeStatus.Resumed, resumed.Status);
        Assert.Equal(["A"], resumed.Reused);
        var job = await _client.WaitForJobAsync(created.Id, j => j.IsTerminal && j.Status != JobStatus.Cancelled);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(created.Id, job.Id);
        Assert.Equal(2, _gate.Calls);
        // The lead planned once: the saved plan was reused.
        Assert.Single((await EventsAsync(created.Id)).Where(e => e.Type == JobEventTypes.PlanCreated));
        Assert.Contains(JobEventTypes.JobResumed, (await EventsAsync(created.Id)).Select(e => e.Type));
    }

    [Theory]
    [InlineData(JobRunner.NeedsHuman)]
    [InlineData(WorkerFailures.OutOfCredit)]
    public async Task A_job_that_needs_a_human_or_ran_out_of_credit_can_be_resumed(string kind)
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a")], "A plan"));
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Build the thing", PassingBuild, null, ["fake-a"], "HEAD", _repo.InitialCommit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed("it stopped", [], kind), scope);

        var resumed = await Service.ResumeAsync(jobId);

        Assert.Equal(JobResumeStatus.Resumed, resumed.Status);
        var job = await _client.WaitForJobAsync(jobId, j => j.IsTerminal && j.FailureKind != kind);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
    }

    [Fact]
    public async Task A_job_recorded_before_the_kind_was_passed_on_can_be_resumed_by_its_reason()
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a")], "A plan"));
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Build the thing", PassingBuild, null, ["fake-a"], "HEAD", _repo.InitialCommit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed,
            new JobFailed("subtask options failed: needs_human; completed: [monitor]", ["monitor"]), scope);

        Assert.Equal(JobResumeStatus.Resumed, (await Service.ResumeAsync(jobId)).Status);
        await _client.WaitForJobAsync(jobId, j => j.IsTerminal && j.Reason?.Contains("needs_human") != true);
    }

    [Theory]
    [InlineData(null, "subtask A failed: Worker timed out; completed: []")]
    [InlineData(null, "plan rejected: read-only subtask is not allowed")]
    public async Task A_job_that_failed_for_any_other_reason_can_be_continued(string? kind, string reason)
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a")], "A plan"));
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Build the thing", PassingBuild, null, ["fake-a"], "HEAD", _repo.InitialCommit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, [], kind), scope);

        Assert.Equal(JobResumeStatus.Resumed, (await Service.ResumeAsync(jobId)).Status);
        var job = await _client.WaitForJobAsync(jobId, j => j.IsTerminal && j.Reason != reason);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
    }

    [Fact]
    public async Task A_job_over_its_budget_cannot_be_continued()
    {
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Build the thing", PassingBuild, null, ["fake-a"], "HEAD", _repo.InitialCommit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed("over budget", [], "budget_exceeded"), scope);

        Assert.Equal(JobResumeStatus.NotResumable, (await Service.ResumeAsync(jobId)).Status);
    }

    [Fact]
    public async Task A_completed_job_cannot_be_resumed()
    {
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Build the thing", PassingBuild, null, ["fake-a"], "HEAD", _repo.InitialCommit, false), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], []), scope);

        Assert.Equal(JobResumeStatus.NotResumable, (await Service.ResumeAsync(jobId)).Status);
    }

    [Fact]
    public async Task Executing_a_plan_swaps_the_workers_the_catalog_knows_and_records_them()
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a"), S("B", "fake-a")], "A plan"));
        var created = await _client.CreateJobAsync(new
        {
            repoPath = _repo.Path,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a", "fake-b" },
            planOnly = true,
        });
        var planned = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Planned, planned.Status);

        var result = await Service.ExecutePlanAsync(created.Id,
            new Dictionary<string, string> { ["B"] = "fake-b", ["A"] = "no-such-worker", ["Z"] = "fake-b" });

        Assert.Equal(JobExecutePlanStatus.Started, result.Status);
        var job = await _client.WaitForJobAsync(created.Id, j => j.IsTerminal);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        var approved = (await EventsAsync(created.Id)).Single(e => e.Type == JobEventTypes.PlanApproved).GetPayload<PlanApproved>();
        Assert.Equal(new Dictionary<string, string> { ["B"] = "fake-b" }, approved.Workers);
        Assert.Equal("fake-b", job.Subtasks.Single(s => s.Id == "B").Worker);
        Assert.Equal("fake-a", job.Subtasks.Single(s => s.Id == "A").Worker);
    }
}
