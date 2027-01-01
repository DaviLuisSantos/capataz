using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// A job accepted at once: the request is validated and job.accepted written before the slow preparation (routing),
/// which goes on in the background and ends in job.created, or in job.failed / job.cancelled.
/// </summary>
public sealed class JobAcceptTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private readonly GatedRouter _router = new();
    private WebApplicationFactory<Program>? _host;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _router.Release();
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A router that holds every decision until it is released; it may also fail instead.</summary>
    private sealed class GatedRouter : IRouter
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? Failure { get; set; }

        public Task Called => _called.Task;

        public RouteRequest? Last { get; private set; }

        public bool SaysQuestion { get; set; }

        public void Release() => _gate.TrySetResult();

        public async Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
        {
            Last = request;
            _called.TrySetResult();
            await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
            if (Failure is not null)
                throw Failure;
            return new RouteDecision(SaysQuestion, "dsh", null, null, false, "reason", "haiku");
        }
    }

    private JobService Start()
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = true;
                o.Router.Executable = "capataz-no-such-claude";
            });
            services.AddSingleton<IRouter>(_router);
            foreach (var name in new[] { "dsh", "codex" })
                services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = name, FileName = $"{name}.txt" }));
        }));
        // Starts the server (its hosted services) before the service is used.
        _host.CreateClient();
        return _host.Services.GetRequiredService<JobService>();
    }

    private static async Task<JobState> WaitTerminalAsync(JobService service, string jobId)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (true)
        {
            var job = await service.GetAsync(jobId);
            Assert.NotNull(job);
            if (job.IsTerminal)
                return job;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Job {jobId} stuck in {job.Status}.");
            await Task.Delay(20);
        }
    }

    private async Task<string[]> TypesAsync(string jobId) =>
        [.. (await _host!.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId))
            .Where(e => e.TaskId == jobId).Select(e => e.Type)];

    private CreateJobRequest Request(string? repoPath = null) =>
        new(repoPath ?? _repo.Path, "Add the thing", null, null, null, null, null);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Accept_returns_before_the_slow_preparation_and_the_job_runs_after_it()
    {
        var service = Start();

        var accepted = await service.AcceptAsync(Request());

        Assert.Equal(JobStatus.Preparing, accepted.Status);
        Assert.False(accepted.IsTerminal);
        Assert.False(string.IsNullOrEmpty(accepted.RepoPath));
        Assert.Equal("Add the thing", accepted.Prompt);
        await _router.Called.WaitAsync(TestTimeouts.Flow);
        // The router is still holding its decision: the job has not been created yet.
        Assert.Equal(JobStatus.Preparing, (await service.GetAsync(accepted.Id))!.Status);
        Assert.Equal([JobEventTypes.JobAccepted], await TypesAsync(accepted.Id));

        _router.Release();
        var job = await WaitTerminalAsync(service, accepted.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(["dsh"], job.AllowedWorkers);
        var types = await TypesAsync(accepted.Id);
        Assert.Equal(JobEventTypes.JobAccepted, types[0]);
        Assert.Equal(JobEventTypes.JobCreated, types[1]);
        // The memory consolidation may already have recorded itself after the terminal event (docs/api.md, "Memory events").
        Assert.Equal(JobEventTypes.JobCompleted, types.Last(t => t != JobEventTypes.MemoryConsolidated));
    }

    [Fact]
    public async Task Lost_mcp_response_recovers_the_accepted_job_by_idempotency_key()
    {
        var service = Start();
        var request = Request() with { Origin = new JobOrigin(JobOrigin.Mcp), IdempotencyKey = "pf-motion-1" };
        var accepted = await service.AcceptAsync(request);
        _router.Release();
        await WaitTerminalAsync(service, accepted.Id);
        var recovered = await service.AcceptAsync(request);
        Assert.Equal(accepted.Id, recovered.Id);
        Assert.True(recovered.Duplicate);
        await Assert.ThrowsAsync<JobValidationException>(() => service.AcceptAsync(request with { Prompt = "another job" }));
    }

    [Fact]
    public async Task A_message_the_page_sends_again_with_its_key_makes_one_job()
    {
        var service = Start();
        var request = Request() with { Origin = new JobOrigin("ui"), IdempotencyKey = "page-1" };

        var same = await Task.WhenAll(service.AcceptAsync(request), service.AcceptAsync(request));
        // The same text sent again on purpose has a key of its own.
        var again = await service.AcceptAsync(request with { IdempotencyKey = "page-2" });

        Assert.Equal(same[0].Id, same[1].Id);
        Assert.Single(same, j => j.Duplicate == true);
        Assert.NotEqual(same[0].Id, again.Id);
        Assert.Null(again.Duplicate);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Closing_the_page_leaves_the_job_running_and_another_device_gets_every_event_once()
    {
        var service = Start();
        var accepted = await service.AcceptAsync(Request());
        using (var page = _host!.CreateClient())
        using (await page.GetAsync($"/jobs/{accepted.Id}/events", HttpCompletionOption.ResponseHeadersRead))
            await _router.Called.WaitAsync(TestTimeouts.Flow);
        _router.Release();
        var job = await WaitTerminalAsync(service, accepted.Id);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);

        using var other = _host.CreateClient();
        static List<long> Ids(IEnumerable<SseFrame> frames) => [.. frames.Where(f => f.Id is not null).Select(f => long.Parse(f.Id!))];
        var all = Ids(await other.ReadJobEventsAsync(accepted.Id));
        var middle = all[all.Count / 2];
        var rest = Ids(await other.ReadJobEventsAsync(accepted.Id, middle));

        Assert.Equal(all.Distinct().Order(), all);
        Assert.Equal(all.Where(id => id > middle), rest);
    }

    [Fact]
    public async Task A_request_an_ai_client_repeats_returns_the_job_it_already_has()
    {
        var service = Start();
        var request = Request() with { Origin = new JobOrigin(JobOrigin.Mcp, "claude-code", "session-1") };

        // Together, as a client that retries does; the origin is not part of what makes them equal.
        var same = await Task.WhenAll(
            service.AcceptAsync(request),
            service.AcceptAsync(request with { Origin = new JobOrigin(JobOrigin.Mcp) }));
        var other = await service.AcceptAsync(request with { TestCommand = "dotnet test" });
        var fromCli = await service.AcceptAsync(Request());
        await _router.Called.WaitAsync(TestTimeouts.Flow);

        Assert.Equal(same[0].Id, same[1].Id);
        Assert.Single(same, j => j.Duplicate == true);
        Assert.Equal(3, new[] { same[0].Id, other.Id, fromCli.Id }.Distinct().Count());
        Assert.Null(other.Duplicate);
        Assert.Null(fromCli.Duplicate);
    }

    [Fact]
    public async Task A_request_that_says_it_is_a_change_is_planned_even_when_the_router_took_it_for_a_question()
    {
        var service = Start();
        _router.SaysQuestion = true;
        _router.Release();

        var accepted = await service.AcceptAsync(Request() with { Question = false });
        var job = await WaitTerminalAsync(service, accepted.Id);

        Assert.False(job.Question);
        Assert.True(job.Decision!.Plan);
    }

    [Fact]
    public async Task A_job_of_an_ai_client_is_left_out_of_the_lead_trial()
    {
        var service = Start();

        await service.AcceptAsync(Request() with { Origin = new JobOrigin(JobOrigin.Mcp) });
        await _router.Called.WaitAsync(TestTimeouts.Flow);

        Assert.False(_router.Last!.PlanTrial);
    }

    [Fact]
    public async Task Accept_validates_the_request_before_writing_anything()
    {
        var service = Start();

        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.AcceptAsync(Request("relative/path")));

        Assert.True(ex.Errors.ContainsKey("repoPath"));
        Assert.False(_router.Called.IsCompleted);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failed_preparation_fails_the_job()
    {
        var service = Start();
        _router.Failure = new InvalidOperationException("router down");

        var accepted = await service.AcceptAsync(Request());
        _router.Release();
        var job = await WaitTerminalAsync(service, accepted.Id);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("router down", job.Reason);
        Assert.DoesNotContain(JobEventTypes.JobCreated, await TypesAsync(accepted.Id));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Cancelling_a_job_being_prepared_stops_the_preparation()
    {
        var service = Start();

        var accepted = await service.AcceptAsync(Request());
        await _router.Called.WaitAsync(TestTimeouts.Flow);

        Assert.Equal(CancelOutcome.CancellationRequested, await service.CancelAsync(accepted.Id));
        var job = await WaitTerminalAsync(service, accepted.Id);

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.DoesNotContain(JobEventTypes.JobCreated, await TypesAsync(accepted.Id));
        // A job that never got created has nothing to resume.
        Assert.Equal(JobResumeStatus.NotResumable, (await service.ResumeAsync(accepted.Id)).Status);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_job_the_server_interrupted_while_preparing_is_prepared_again()
    {
        var service = Start();
        var store = _host!.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobAccepted, new JobAccepted(Request()), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(JobService.PreparingInterruptedReason, []), scope);

        Assert.Equal(JobResumeStatus.Resumed, (await service.ResumeAsync(jobId)).Status);

        await _router.Called.WaitAsync(TestTimeouts.Flow);
        Assert.Equal(JobStatus.Preparing, (await service.GetAsync(jobId))!.Status);
        _router.Release();
        await WaitTerminalAsync(service, jobId);
        Assert.Equal([JobEventTypes.JobAccepted, JobEventTypes.JobFailed, JobEventTypes.JobResumed, JobEventTypes.JobCreated],
            (await TypesAsync(jobId)).Where(t => t.StartsWith("job.", StringComparison.Ordinal)).Take(4));
    }
}
