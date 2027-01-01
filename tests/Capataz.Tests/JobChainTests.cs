using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A job that waits for others starts when they reach its condition, and not at all when they cannot.</summary>
public sealed class JobChainTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private readonly GateWorker _gate = new();
    private WebApplicationFactory<Program> _host = null!;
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
        _gate.Open.TrySetResult();
        _host.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>"fake-gate": writes a file per run, the first one only once the gate opens.</summary>
    private sealed class GateWorker : IWorker
    {
        private int _calls;

        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "fake-gate";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
                await Open.Task.WaitAsync(cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, $"run{call}.txt"), "done\n", CancellationToken.None);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), $"Wrote run{call}.txt.", false, false, TimeSpan.Zero, 0m);
        }
    }

    private JobService Service => _host.Services.GetRequiredService<JobService>();

    private IEventStore Store => _host.Services.GetRequiredService<IEventStore>();

    private CreateJobRequest Request(string prompt) =>
        new(_repo.Path, prompt, "exit 0", "exit 0", ["fake-gate"], null, null, SkipPlan: true);

    private Task<JobState> EndOf(string id) => _client.WaitForJobAsync(id, j => j.IsTerminal);

    /// <summary>A job as an earlier run of the server left it: nothing here runs it.</summary>
    private async Task<string> RecordedAsync(CreateJobRequest? request = null)
    {
        var id = Guid.CreateVersion7().ToString("N");
        await Store.AppendAsync(id, JobEventTypes.JobAccepted, new JobAccepted(request ?? Request("first")), new EventScope(id, null));
        return id;
    }

    private Task FailAsync(string id, string reason) =>
        Store.AppendAsync(id, JobEventTypes.JobFailed, new JobFailed(reason, []), new EventScope(id, null));

    [Theory]
    [InlineData(WaitConditions.Completed, true)]
    [InlineData(WaitConditions.Verified, false)]
    [InlineData(WaitConditions.Merged, null)]
    public void Each_condition_asks_something_else_of_a_job_that_completed_without_tests(string until, bool? met)
    {
        var job = FakeCapatazHandler.Job("a", JobStatus.Completed) with { TestCommand = null, IntegrationBranch = "capataz/job-a" };

        Assert.Equal(met, JobChain.Judge("a", job, until).Met);
        // Merged is as far as a job goes; discarded before that, it never gets there.
        Assert.True(JobChain.Judge("a", job with { Merged = true, TestCommand = "test" }, until).Met);
        Assert.False(JobChain.Judge("a", job with { Discarded = true }, until).Met);
    }

    [Fact]
    public void A_job_that_may_still_be_resumed_is_waited_for()
    {
        var failed = FakeCapatazHandler.Job("a", JobStatus.Failed);

        Assert.False(JobChain.Judge("a", failed with { Reason = "tests failed" }, WaitConditions.Completed).Met);
        Assert.Null(JobChain.Judge("a", failed with { Reason = JobRunner.ShutdownReason }, WaitConditions.Completed).Met);
        Assert.Null(JobChain.Judge("a", failed with { Status = JobStatus.Cancelled, Paused = true }, WaitConditions.Completed).Met);
        Assert.False(JobChain.Judge("a", failed with { Status = JobStatus.Cancelled }, WaitConditions.Completed).Met);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_second_job_starts_from_the_result_of_the_first()
    {
        var first = await Service.AcceptAsync(Request("first"));
        var second = await Service.AcceptAsync(Request("second") with { WaitFor = [first.Id, first.Id], ContinuesFrom = first.Id });

        Assert.Equal([first.Id], second.WaitsFor!.Jobs);
        Assert.True(second.Deferred);
        // Neither a deferred job nor a restart waits for a job that only waits.
        var jobs = _host.Services.GetRequiredService<JobRunnerHost>();
        await _client.WaitForJobAsync(first.Id, _ => jobs.Running == 2 && _host.Services.GetRequiredService<JobAdmission>().Active(jobs) == 1);
        // There is nothing to start from yet.
        Assert.Equal(JobReleaseStatus.NotReady, (await Service.ReleaseAsync(second.Id)).Status);

        _gate.Open.SetResult();
        var done = await EndOf(second.Id);

        Assert.True(done.Status == JobStatus.Completed, done.Reason);
        Assert.Null(done.WaitsFor);
        Assert.Equal((await EndOf(first.Id)).IntegrationCommit, done.BaseCommit);
        var tree = await new GitClient().RunAsync(_repo.Path, ["ls-tree", "--name-only", done.IntegrationBranch!], CancellationToken.None);
        Assert.Contains("run1.txt", tree.StdOut);
        Assert.Contains("run2.txt", tree.StdOut);
    }

    [Fact]
    public async Task A_job_does_not_start_when_the_one_it_waits_for_fails_and_waits_again_when_resumed()
    {
        var first = await RecordedAsync();
        var second = await Service.AcceptAsync(Request("second") with { WaitFor = [first] });
        await FailAsync(first, "tests failed");

        var ended = await EndOf(second.Id);

        Assert.Equal((JobStatus.Failed, JobChain.WaitFailed), (ended.Status, ended.FailureKind));
        Assert.Contains("tests failed", ended.Reason);
        var refused = await Assert.ThrowsAsync<JobValidationException>(() => Service.AcceptAsync(Request("third") with { WaitFor = [first] }));
        Assert.Contains("waitFor", refused.Errors.Keys);

        // The first one goes on: the second, resumed, waits for it again.
        await Store.AppendAsync(first, JobEventTypes.JobResumed, new JobResumed([]), new EventScope(first, null));
        await _client.WaitForJobAsync(second.Id, _ => !_host.Services.GetRequiredService<JobRunnerHost>().IsRunning(second.Id));
        Assert.Equal(JobResumeStatus.Resumed, (await Service.ResumeAsync(second.Id)).Status);
        Assert.Equal([first], (await Service.GetAsync(second.Id))!.WaitsFor!.Jobs);
        Assert.Equal(CancelOutcome.CancellationRequested, await Service.CancelAsync(second.Id));
        Assert.Equal(JobStatus.Cancelled, (await EndOf(second.Id)).Status);
    }

    [Fact]
    public async Task A_wait_left_by_a_shutdown_goes_on_and_can_be_released()
    {
        _gate.Open.SetResult();
        var first = await RecordedAsync();
        var second = await RecordedAsync(Request("second") with { WaitFor = [first], WaitUntil = WaitConditions.Merged });

        Assert.True((await Service.GetAsync(second))!.Deferred);
        Assert.True(await Service.ReadmitAsync(second));
        await _client.WaitForJobAsync(second, _ => _host.Services.GetRequiredService<JobAdmission>().Waiting == 1);
        Assert.DoesNotContain(await Store.ReadJobAsync(second), e => e.Type == JobEventTypes.JobReady);

        Assert.Equal(JobReleaseStatus.Released, (await Service.ReleaseAsync(second)).Status);
        var done = await EndOf(second);

        Assert.True(done.Status == JobStatus.Completed, done.Reason);
        Assert.Equal(JobChain.Released, (await Store.ReadJobAsync(second)).Single(e => e.Type == JobEventTypes.JobReady).GetPayload<JobReady>().Reason);
        Assert.Equal(JobReleaseStatus.NotWaiting, (await Service.ReleaseAsync(second)).Status);
    }

    [Fact]
    public async Task A_request_that_could_never_start_is_refused()
    {
        async Task<string> RefusedAsync(CreateJobRequest request) =>
            Assert.Single((await Assert.ThrowsAsync<JobValidationException>(() => Service.AcceptAsync(request))).Errors.Keys);

        var first = await RecordedAsync();
        // Only a job that exists can be waited for, which is what keeps two jobs from waiting for each other.
        Assert.Equal("waitFor", await RefusedAsync(Request("x") with { WaitFor = ["no-such-job"] }));
        Assert.Equal("waitUntil", await RefusedAsync(Request("x") with { WaitFor = [first], WaitUntil = "someday" }));
        Assert.Equal("waitUntil", await RefusedAsync(Request("x") with { WaitUntil = WaitConditions.Merged }));
        Assert.Equal("waitFor", await RefusedAsync(Request("x") with { WaitFor = [first], Chat = true, SkipPlan = null }));
    }
}
