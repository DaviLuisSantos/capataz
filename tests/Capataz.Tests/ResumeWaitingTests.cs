using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The wait for quota and the partial work of a subtask outlive the server.</summary>
public class ResumeWaitingTests
{
    private const string QuotaFailure = "Third-party quota reached. Resets in 2h.";

    private static Subtask S(string worker) => new("A", "Title A", "Do A", ["half.txt", "rest.txt"], [], "done", worker);

    /// <summary>Keeps what it found of the work of the one before and writes rest.txt.</summary>
    private sealed class HeirWorker : IWorker
    {
        public string Name => "fake-heir";
        public bool FoundHalf { get; private set; }

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            FoundHalf = File.Exists(Path.Combine(workingDirectory, "half.txt"));
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "rest.txt"), "rest\n", cancellationToken);
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero, 0m);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_resumed_subtask_continues_from_the_partial_work_on_its_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var factory = new CapatazFactory();
        var heir = new HeirWorker();
        using var server = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IWorker>(heir)));
        using var client = server.CreateClient();
        var store = server.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var taskId = Guid.CreateVersion7().ToString("N");
        var branch = JobScheduler.BranchName(jobId, "A");
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "-b", branch]);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "half.txt"), "half\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "half"]);
        var partial = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        await repo.Git.RunCheckedAsync(repo.Path, ["checkout", "-q", "main"]);

        var job = new EventScope(jobId, null);
        var subtask = new EventScope(jobId, "A");
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(repo.Path, "Build the thing", "exit 0", null, ["fake-heir"], "HEAD", repo.InitialCommit, false), job);
        await store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([S("fake-heir")]), [], []), job);
        await store.AppendAsync(jobId, JobEventTypes.SubtaskScheduled, new SubtaskScheduled("A", taskId, "fake-a", branch, []), job);
        await store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "Do A", "fake-a", null, 60, "HEAD", repo.InitialCommit, [], branch), subtask);
        await store.AppendAsync(taskId, EventTypes.ChangesCommitted, new ChangesCommitted(partial, ["half.txt"]), subtask);
        await store.AppendAsync(taskId, EventTypes.TaskFailed, new TaskFailed(QuotaFailure), subtask);
        await store.AppendAsync(jobId, JobEventTypes.SubtaskWaiting, new SubtaskWaiting("A", "fake-a", QuotaFailure, null), job);
        await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(JobRunner.ShutdownReason, []), job);

        var resumed = await server.Services.GetRequiredService<JobService>().ResumeAsync(jobId);

        Assert.Equal(JobResumeStatus.Resumed, resumed.Status);
        var ended = await client.WaitForJobAsync(jobId, j => j.IsTerminal);
        Assert.True(ended.Status == JobStatus.Completed, ended.Reason);
        Assert.True(heir.FoundHalf);
        var last = (await store.ReadJobAsync(jobId)).Last(e => e.Type == JobEventTypes.SubtaskScheduled).GetPayload<SubtaskScheduled>();
        Assert.Equal(("fake-heir", "fake-a"), (last.Worker, last.ContinuesFrom));
        var delivered = await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", ended.IntegrationBranch!]);
        Assert.Contains("half.txt", delivered);
        Assert.Contains("rest.txt", delivered);
    }

    /// <param name="secondRuns">The end comes while another worker continues, and not during the wait for quota.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Only_a_shutdown_keeps_the_partial_work(bool byShutdown, bool secondRuns)
    {
        using var shutdown = new CancellationTokenSource();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var end = byShutdown ? shutdown : cancel;

        var (tip, initial) = await RunAsync(secondRuns ? ["solo", "other"] : ["solo"], cancel, shutdown.Token,
            async (request, run, repo, health) =>
            {
                if (run == 2)
                {
                    // As the orchestrator ends a run whose job stops: its branch goes away.
                    await end.CancelAsync();
                    await repo.Git.RunCheckedAsync(repo.Path, ["branch", "-D", request.Branch]);
                    return new SubtaskOutcome("A", "t", false, "Cancelled by request.", null);
                }
                await repo.Git.RunCheckedAsync(repo.Path, ["branch", request.Branch, repo.InitialCommit]);
                health.RecordFailure(request.Subtask.Worker, QuotaFailure, request.Model);
                return new SubtaskOutcome("A", "t", false, QuotaFailure, null, PartialCommit: repo.InitialCommit);
            },
            onWait: end);

        Assert.Equal(byShutdown ? initial : null, tip);
    }

    [Fact]
    public async Task A_job_cancelled_during_the_repair_of_a_subtask_leaves_no_branch()
    {
        using var cancel = new CancellationTokenSource();

        var (tip, _) = await RunAsync(["solo"], cancel, CancellationToken.None,
            async (request, _, repo, _) =>
            {
                await repo.Git.RunCheckedAsync(repo.Path, ["branch", request.Branch, repo.InitialCommit]);
                return new SubtaskOutcome("A", "t", false, "build failed: error CS1002", repo.InitialCommit);
            },
            onRepair: cancel);

        Assert.Null(tip);
    }

    /// <summary>
    /// The web server waits for its open connections before the services registered ahead of it stop. A job still waiting then
    /// would run in this server and, resumed, in the next one, which already has the port.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_job_waiting_for_quota_ends_before_the_web_server_stops()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var factory = new CapatazFactory();
        var webServer = new WebServerStop();
        await using var server = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddHostedService(_ => webServer)));
        using var client = server.CreateClient();
        var store = server.Services.GetRequiredService<IEventStore>();
        var jobs = server.Services.GetRequiredService<JobRunnerHost>();
        server.Services.GetRequiredService<IWorkerHealth>().RecordFailure("fake-a", QuotaFailure);
        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path, prompt = "Build the thing", testCommand = "exit 0", allowedWorkers = new[] { "fake-a" }, skipPlan = true,
        });
        await client.WaitForJobAsync(created.Id, j => j.Subtasks.Any(s => s.Waiting is not null));
        (int Running, TaskEvent? Last) atStop = (-1, null);
        // What the job learned may still be written after its end.
        webServer.OnStop = async () => atStop = (jobs.Running, (await store.ReadAsync(created.Id)).LastOrDefault(e => e.Type != JobEventTypes.MemoryConsolidated));

        await server.Services.GetRequiredService<IHost>().StopAsync();

        Assert.Equal(0, atStop.Running);
        Assert.Equal(JobEventTypes.JobFailed, atStop.Last?.Type);
        Assert.Equal(JobRunner.ShutdownReason, atStop.Last!.GetPayload<JobFailed>().Reason);
    }

    /// <summary>The same for the queue of tasks: a task put back in the queue by the next server must not still run in this one.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_task_queue_ends_before_the_web_server_stops()
    {
        using var factory = new CapatazFactory();
        var webServer = new WebServerStop();
        await using var server = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddHostedService(_ => webServer)));
        using var client = server.CreateClient();
        var queue = server.Services.GetServices<IHostedService>().OfType<BackgroundService>()
            .Single(s => s.GetType().Name == "TaskRunnerHostedService");
        bool? endedAtStop = null;
        webServer.OnStop = () =>
        {
            endedAtStop = queue.ExecuteTask?.IsCompleted;
            return Task.CompletedTask;
        };

        await server.Services.GetRequiredService<IHost>().StopAsync();

        Assert.True(endedAtStop);
    }

    /// <summary>Stops when the web server does: registered last, the first to.</summary>
    private sealed class WebServerStop : IHostedService
    {
        public Func<Task> OnStop { get; set; } = () => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private int _stopped;

        /// <summary>Only the first stop counts: disposing the factory stops the host again, with the services already gone.</summary>
        public Task StopAsync(CancellationToken cancellationToken) =>
            Interlocked.Exchange(ref _stopped, 1) == 0 ? OnStop() : Task.CompletedTask;
    }

    [Fact]
    public async Task Startup_finds_the_jobs_that_waited_for_quota_when_the_server_stopped()
    {
        await using var h = await CoreHarness.CreateAsync();
        async Task Job(string id, params (string Type, object Payload)[] events)
        {
            var scope = new EventScope(id, null);
            await h.Store.AppendAsync(id, JobEventTypes.JobCreated,
                new JobCreated("no-such-folder", "Build the thing", null, null, ["fake"], "HEAD", "abc", false), scope);
            foreach (var (type, payload) in events)
                await h.Store.AppendAsync(id, type, payload, scope);
        }
        var planned = (JobEventTypes.PlanCreated, (object)new PlanCreated(1, new Plan([S("fake")]), [], []));
        var waiting = (JobEventTypes.SubtaskWaiting, (object)new SubtaskWaiting("A", "fake", QuotaFailure, null));
        var planWaiting = (JobEventTypes.PlanWaiting, (object)new PlanWaiting("claude", QuotaFailure, null));
        var scheduled = (JobEventTypes.SubtaskScheduled, (object)new SubtaskScheduled("A", "t", "fake", "branch", []));
        var stopped = (JobEventTypes.JobFailed, (object)new JobFailed(JobRunner.ShutdownReason, []));
        await Job("stopped-waiting", planned, waiting, stopped);
        await Job("stopped-waiting-for-a-lead", planWaiting, stopped);
        await Job("stopped-running", planned, waiting, scheduled, stopped);
        await Job("stopped-and-discarded", planned, waiting, stopped, (JobEventTypes.JobDiscarded, new JobDiscarded([])));
        await Job("crashed-waiting", planned, waiting);
        await Job("crashed-running", planned, waiting, scheduled);

        await h.Initializer.InitializeAsync();

        Assert.Equal(["crashed-waiting", "stopped-waiting", "stopped-waiting-for-a-lead"], h.Initializer.WaitingJobIds.Order(StringComparer.Ordinal));
        Assert.Equal(["crashed-running", "crashed-waiting"], h.Initializer.InterruptedJobIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Startup_finds_the_jobs_the_clean_stop_of_the_previous_run_ended()
    {
        await using var h = await CoreHarness.CreateAsync();
        File.Delete(h.Paths.LastStartFile);
        var clock = new SetClock();
        var store = new SqliteEventStore(h.Db, h.Hub, clock);
        var initializer = new CapatazInitializer(
            h.Db, store, h.Queue, h.Worktrees, h.Paths, clock, NullLogger<CapatazInitializer>.Instance);
        async Task Ended(int day, int hour, string id, string reason, bool prepared = true, params (string Type, object Payload)[] then)
        {
            clock.Now = UsageEnv.Utc(2026, 12, day, hour);
            var scope = new EventScope(id, null);
            if (prepared)
                await store.AppendAsync(id, JobEventTypes.JobCreated,
                    new JobCreated("no-such-folder", "Build the thing", null, null, ["fake"], "HEAD", "abc", false), scope);
            else
                await store.AppendAsync(id, JobEventTypes.JobAccepted,
                    new JobAccepted(new CreateJobRequest("no-such-folder", "Build the thing", null, null, null, null, null)), scope);
            await store.AppendAsync(id, JobEventTypes.JobFailed, new JobFailed(reason, []), scope);
            foreach (var (type, payload) in then)
                await store.AppendAsync(id, type, payload, scope);
        }
        async Task<IEnumerable<string>> StartAsync(int hour)
        {
            clock.Now = UsageEnv.Utc(2026, 12, 10, hour);
            await initializer.InitializeAsync();
            return initializer.StoppedJobIds.Order(StringComparer.Ordinal);
        }
        await Ended(9, 11, "day-before", JobRunner.ShutdownReason);
        await Ended(10, 11, "first-run", JobRunner.ShutdownReason);

        // No start was recorded yet: the last 24 hours count.
        Assert.Equal(["first-run"], await StartAsync(12));

        await Ended(10, 13, "running", JobRunner.ShutdownReason);
        await Ended(10, 13, "preparing", JobService.PreparingInterruptedReason, prepared: false);
        await Ended(10, 13, "failed", "build failed");
        await Ended(10, 13, "discarded", JobRunner.ShutdownReason, then: (JobEventTypes.JobDiscarded, new JobDiscarded([])));
        Assert.Equal(["preparing", "running"], await StartAsync(14));
        Assert.Empty(await StartAsync(15));
    }

    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private delegate Task<SubtaskOutcome> RunSubtask(SubtaskRunRequest request, int run, TempGitRepo repo, IWorkerHealth health);

    /// <summary>Schedules the subtask A until its job is cancelled.</summary>
    /// <param name="onWait">Cancelled once the subtask waits for quota.</param>
    /// <param name="onRepair">Cancelled once the subtask is being repaired.</param>
    /// <returns>Where the branch of the subtask ended, null when it is gone, and the first commit of the repository.</returns>
    private static async Task<(string? Tip, string Initial)> RunAsync(
        string[] workers, CancellationTokenSource cancel, CancellationToken shutdown, RunSubtask run,
        CancellationTokenSource? onWait = null, CancellationTokenSource? onRepair = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Workers[workers[0]] = new() { QuotaSource = workers[0] };
        h.Repair.Handler = _ =>
        {
            onRepair?.Cancel();
            return FakeRepairEngine.Failure();
        };
        var options = Options.Create(h.Options);
        var clock = new HeldClock(onWait);
        var health = Build.WorkerHealthTracker(options, clock);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var catalog = Build.WorkerCatalog(registry, options, health: health);
        var scheduler = Build.JobScheduler(
            new ScriptedRunner((request, n) => run(request, n, repo, health)), h.Store, h.Repair, h.Guard,
            Build.ModelPolicy(h.Store, options, h.Guard, catalog, health: health), catalog, health,
            worktrees: h.Worktrees, options: options, paths: h.Paths, time: clock);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = workers });

        var result = await scheduler.RunAsync(jobId, new Plan([S(workers[0])]), job, 60, cancel.Token, shutdown: shutdown)
            .WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Cancelled);
        return (await h.Worktrees.ResolveCommitAsync(repo.Path, $"refs/heads/{JobScheduler.BranchName(jobId, "A")}"), repo.InitialCommit);
    }

    private sealed class ScriptedRunner(Func<SubtaskRunRequest, int, Task<SubtaskOutcome>> run) : ISubtaskRunner
    {
        private int _runs;

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct) => run(request, ++_runs);
    }

    /// <summary>A clock that stands still: a wait on it only ends when it is cancelled, which <paramref name="onWait"/> does.</summary>
    private sealed class HeldClock(CancellationTokenSource? onWait) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => UsageEnv.Utc(2026, 12, 23);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Without waiting for it: who listens includes the wait that is still being made.
            _ = onWait?.CancelAsync();
            return new IdleTimer();
        }
    }

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
