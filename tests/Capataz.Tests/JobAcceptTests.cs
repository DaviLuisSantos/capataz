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

        public void Release() => _gate.TrySetResult();

        public async Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
        {
            _called.TrySetResult();
            await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
            if (Failure is not null)
                throw Failure;
            return new RouteDecision(false, "dsh", null, null, false, "reason", "haiku");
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
            await Task.Delay(100);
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
        Assert.Equal(JobEventTypes.JobCompleted, types[^1]);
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
}
