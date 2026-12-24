using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A worker that gives no output is told as silent, then stopped, and its work is kept.</summary>
public class WorkerSilentTests
{
    /// <summary>The limit of silence a run has when nothing was configured.</summary>
    private static readonly int Limit = new StuckDetectionOptions().MaxIdleSeconds;

    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 12, 23);

    /// <summary>A clock that only moves when told; each move is one tick of the timers alive.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = Start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
                _timers.Add(timer);
            return timer;
        }

        public void Advance(int seconds)
        {
            ManualTimer[] alive;
            lock (_gate)
            {
                _now += TimeSpan.FromSeconds(seconds);
                alive = [.. _timers];
            }
            foreach (var timer in alive)
                timer.Tick();
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            public void Tick() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
                lock (owner._gate)
                    owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Writes a file, says one line when asked and then nothing, until it is stopped.</summary>
    private sealed class MuteWorker : IWorker
    {
        public string Name => "mute";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MaySpeak { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Spoke { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "half.txt"), "half\n", cancellationToken);
            Started.TrySetResult();
            await MaySpeak.Task.WaitAsync(cancellationToken);
            // Neither a tool nor plain text: a line the loop detection has no use for.
            await onProgress(new OutputLine(OutputStream.StdOut, """{"type":"status"}"""));
            Spoke.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("not reached");
        }
    }

    [Fact]
    public async Task Any_output_restarts_the_count_and_the_limit_stops_the_run_with_its_work_committed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var time = new ManualTime();
        var worker = new MuteWorker();
        var orchestrator = Build.TaskOrchestrator(
            h.Store, h.Hub, new WorkerRegistry([worker]), h.Worktrees, new Verifier(h.Worktrees), h.Paths, time,
            NullLogger<TaskOrchestrator>.Instance);
        var id = Guid.CreateVersion7().ToString("N");
        await h.Store.AppendAsync(id, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "change it", worker.Name, null, 60, "HEAD", repo.InitialCommit),
            new EventScope("job", "A"), CancellationToken.None);
        async Task<List<DateTimeOffset?>> ToldAsync() => (await h.Store.ReadAsync(id))
            .Where(e => e.Type is EventTypes.WorkerSilent or EventTypes.WorkerResumed)
            .Select(e => e.Type == EventTypes.WorkerSilent ? e.GetPayload<WorkerSilent>().Since : (DateTimeOffset?)null)
            .ToList();
        async Task WaitForToldAsync(int count) => Assert.True(await h.WaitUntilAsync(async () => (await ToldAsync()).Count == count));

        var run = orchestrator.RunAsync(id, CancellationToken.None, CancellationToken.None);
        await worker.Started.Task.WaitAsync(TestTimeouts.Flow);
        time.Advance(100);
        await WaitForToldAsync(1);
        worker.MaySpeak.TrySetResult();
        await worker.Spoke.Task.WaitAsync(TestTimeouts.Flow);
        time.Advance(1);
        await WaitForToldAsync(2);
        // Past the limit since the start, not since the line.
        time.Advance(Limit - 50);
        await WaitForToldAsync(3);
        Assert.False(run.IsCompleted);
        time.Advance(60);
        await run.WaitAsync(TestTimeouts.Flow);

        DateTimeOffset?[] expected = [Start, null, Start.AddSeconds(100)];
        Assert.Equal(expected, await ToldAsync());
        var state = TaskProjection.Fold(await h.Store.ReadAsync(id))!;
        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        Assert.Equal(StuckDetector.SilentReason(Limit), state.Reason);
        Assert.Equal(["half.txt"], state.Changes?.Files);
    }

    [Fact]
    public async Task The_time_a_tool_runs_is_not_silence()
    {
        using var dir = new TempDir();
        var time = new ManualTime();
        var recorder = Build.ToolCallRecorder(new DataPaths(dir.Path), time, NullLogger<ToolCallRecorder>.Instance);
        using var calls = recorder.Begin("job", "task", "A", ToolCallSource.Worker, "mute");
        calls.Feed("""{"type":"tool_call","callId":"c1","tool":"bash","input":{"command":"dotnet test"}}""");
        using var run = new CancellationTokenSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = run.Token.Register(() => stopped.TrySetResult());
        var detector = new StuckDetector(new StuckDetectionOptions(), time);
        var told = 0;
        using var looks = new SemaphoreSlim(0);
        bool IsBusy()
        {
            var busy = calls.IsToolRunning;
            looks.Release();
            return busy;
        }
        await using var watch = new SilenceWatch(
            detector, time, IsBusy, _ => { Interlocked.Increment(ref told); return Task.CompletedTask; }, run);
        // A look starts only after the one before is over.
        async Task LookAsync(int seconds)
        {
            time.Advance(seconds);
            Assert.True(await looks.WaitAsync(TestTimeouts.Flow));
        }

        await LookAsync(Limit * 2);
        await LookAsync(1);
        calls.Feed("""{"type":"tool_result","callId":"c1","status":"completed"}""");
        await LookAsync(1);
        Assert.Equal(0, Volatile.Read(ref told));
        Assert.False(run.IsCancellationRequested);

        time.Advance(Limit);
        await stopped.Task.WaitAsync(TestTimeouts.Flow);
        Assert.Equal(StuckDetector.SilentReason(Limit), detector.TriggeredReason);
    }

    /// <summary>The first <paramref name="mutes"/> runs leave partial work and go mute.</summary>
    private sealed class MuteRunner(int mutes) : ISubtaskRunner
    {
        public List<SubtaskRunRequest> Requests { get; } = [];

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Requests.Count > mutes
                ? new SubtaskOutcome(request.Subtask.Id, "t", true, null, "def")
                : new SubtaskOutcome(request.Subtask.Id, "t", false, StuckDetector.SilentReason(Limit), "abc", PartialCommit: "abc"));
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task With_no_other_worker_the_mute_one_gets_one_more_try(int mutes, bool succeeds)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = new MuteRunner(mutes);
        var options = Options.Create(h.Options);
        var registry = new WorkerRegistry([new FakeWorker(new FakeWorkerOptions { Name = "solo" })]);
        var scheduler = Build.JobScheduler(
            runner, h.Store, h.Repair, h.Guard, h.Policy, Build.WorkerCatalog(registry, options), options: options, paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["solo"] });
        var plan = new Plan([new Subtask("A", "Title A", "Do A", [], [], "done", "solo")]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.Equal(succeeds, result.Succeeded);
        Assert.Equal(["solo", "solo"], runner.Requests.Select(r => r.Subtask.Worker));
        Assert.Equal("solo", runner.Requests[1].Continues?.Worker);
        if (!succeeds)
            Assert.Equal($"subtask A failed: {StuckDetector.SilentReason(Limit)}", result.FailureReason);
        Assert.Empty(h.Repair.Calls);
    }
}
