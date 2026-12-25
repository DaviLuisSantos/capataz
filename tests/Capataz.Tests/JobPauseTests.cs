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

/// <summary>A pause is a cancel the log marks as one: the job ends cancelled and paused, and goes on when resumed.</summary>
public sealed class JobPauseTests : IAsyncLifetime
{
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

    private IEventStore Store => _host!.Services.GetRequiredService<IEventStore>();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_paused_job_says_so_before_it_is_cancelled_and_resumes_with_its_finished_subtask()
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a"), S("B", "fake-gate", "A")], "A plan"));
        var created = await _client.CreateJobAsync(new
        {
            repoPath = _repo.Path,
            prompt = "Build the thing",
            testCommand = "exit 0",
            buildCommand = "exit 0",
            allowedWorkers = new[] { "fake-a", "fake-gate" },
        });
        // B only starts once A has succeeded.
        await _client.WaitForJobAsync(created.Id, _ => _gate.Calls > 0);

        Assert.Equal("requested", (await Service.PauseAsync(created.Id, "test")).Status);

        var host = _host!.Services.GetRequiredService<JobRunnerHost>();
        var paused = await _client.WaitForJobAsync(created.Id, j => j.IsTerminal && !host.IsRunning(created.Id));
        Assert.Equal(JobStatus.Cancelled, paused.Status);
        Assert.True(paused.Paused);
        var types = (await Store.ReadJobAsync(created.Id)).Where(e => e.TaskId == created.Id).Select(e => e.Type).ToList();
        Assert.InRange(types.IndexOf(JobEventTypes.JobPauseRequested), 0, types.IndexOf(JobEventTypes.JobCancelled) - 1);
        Assert.Equal("notRunning", (await Service.PauseAsync(created.Id, "test")).Status);

        var resumed = await Service.ResumeAsync(created.Id);

        Assert.Equal(JobResumeStatus.Resumed, resumed.Status);
        Assert.Equal(["A"], resumed.Reused);
        var job = await _client.WaitForJobAsync(created.Id, j => j.IsTerminal && j.Status != JobStatus.Cancelled);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.False(job.Paused);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_job_paused_before_it_was_prepared_is_prepared_when_resumed()
    {
        _factory.Lead.Reset();
        _factory.Lead.Enqueue(new Plan([S("A", "fake-a")], "A plan"));
        var jobId = Guid.CreateVersion7().ToString("N");
        // Accepted and not running here: the pause ends it at once.
        await Store.AppendAsync(jobId, JobEventTypes.JobAccepted,
            new JobAccepted(new CreateJobRequest(_repo.Path, "Build the thing", "exit 0", "exit 0", ["fake-a"], "HEAD", false)),
            new EventScope(jobId, null));

        Assert.Equal("notFound", (await Service.PauseAsync("no-such-job", "test")).Status);
        Assert.Equal("paused", (await Service.PauseAsync(jobId, "test")).Status);
        Assert.True((await Service.GetAsync(jobId))!.Paused);

        Assert.Equal(JobResumeStatus.Resumed, (await Service.ResumeAsync(jobId)).Status);

        var job = await _client.WaitForJobAsync(jobId, j => j.IsTerminal && j.Status != JobStatus.Cancelled);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
    }
}
