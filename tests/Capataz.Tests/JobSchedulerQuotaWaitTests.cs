using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A subtask whose workers are all out of quota waits for the first one back instead of failing.</summary>
public class JobSchedulerQuotaWaitTests
{
    private const string QuotaFailure = "Third-party quota reached. Resets in 2h.";

    [Fact]
    public async Task With_no_other_worker_the_subtask_waits_and_continues_when_the_quota_is_back()
    {
        var run = await RunAsync(["solo"], failures: 1);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(["solo", "solo"], run.Requests.Select(r => r.Subtask.Worker));
        Assert.Equal(new SubtaskWaiting("main", "solo", QuotaFailure, JumpingClock.Start.AddHours(2)), Assert.Single(run.Waits));
        Assert.Equal(JumpingClock.Start.AddHours(2), run.Clock.Now);
        var prior = run.Requests[1].Continues;
        Assert.Equal(("solo", QuotaFailure), (prior?.Worker, prior?.Reason));
    }

    /// <summary>The policy stops the subtask before it runs, for a quota that takes longer than the ceiling.</summary>
    [Fact]
    public async Task A_wait_past_the_ceiling_fails_with_the_error_of_the_provider()
    {
        var run = await RunAsync(
            ["solo"], failures: 0, spentBefore: true, readingSpentFor: TimeSpan.FromHours(24), configure: o => o.Admission.MaxWaitHours = 1);

        Assert.False(run.Result.Succeeded);
        Assert.StartsWith("subtask main failed: " + JobScheduler.NoWorkerWithQuota + QuotaFailure, run.Result.FailureReason);
        Assert.Empty(run.Requests);
        Assert.Single(run.Waits);
        Assert.Equal(JumpingClock.Start.AddHours(1), run.Clock.Now);
    }

    [Fact]
    public async Task With_another_worker_there_is_no_wait()
    {
        var run = await RunAsync(["solo", "other"], failures: 1);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(["solo", "other"], run.Requests.Select(r => r.Subtask.Worker));
        Assert.Empty(run.Waits);
        Assert.Equal(JumpingClock.Start, run.Clock.Now);
    }

    [Fact]
    public async Task After_the_wait_the_subtask_stays_on_its_worker_and_not_on_another_of_the_same_account()
    {
        var run = await RunAsync(["solo", "twin"], failures: 1, configure: o => o.Workers["twin"] = new() { QuotaSource = "solo" });

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(["solo", "solo"], run.Requests.Select(r => r.Subtask.Worker));
        Assert.Equal("solo", Assert.Single(run.Waits).Worker);
    }

    [Fact]
    public async Task An_open_circuit_with_a_known_return_is_waited_for_before_the_first_run()
    {
        var run = await RunAsync(["solo"], failures: 0, spentBefore: true);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Null(Assert.Single(run.Requests).Continues);
        Assert.Equal(new SubtaskWaiting("main", "solo", QuotaFailure, JumpingClock.Start.AddHours(2)), Assert.Single(run.Waits));
        Assert.Equal([TimeSpan.FromHours(2)], run.StartedAt);
    }

    /// <summary>The usage reading still says spent when the circuit closes: the subtask looks again at the next poll.</summary>
    [Fact]
    public async Task A_subtask_the_policy_stopped_runs_when_the_policy_lets_its_worker_back()
    {
        var run = await RunAsync(["solo"], failures: 0, spentBefore: true, readingSpentFor: new TimeSpan(2, 1, 0));

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal("solo", Assert.Single(run.Requests).Subtask.Worker);
        Assert.Single(run.Waits);
        Assert.Equal([new TimeSpan(2, 2, 0)], run.StartedAt);
    }

    [Fact]
    public async Task A_rate_limit_without_a_return_time_doubles_the_pause_up_to_the_poll_interval()
    {
        var run = await RunAsync(
            ["solo"], failures: 4, failure: "HTTP 429 too many requests", configure: o => o.Admission.PollSeconds = 200);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal([0, 60, 180, 380, 580], run.StartedAt.Select(t => (int)t.TotalSeconds));
    }

    [Fact]
    public async Task A_worker_out_of_the_free_calls_of_the_job_hands_its_partial_work_to_another_free_one()
    {
        using var dir = new TempDir();
        var clock = new JumpingClock();
        var pauses = 0;
        using var calls = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true }, clock, _ => pauses++);
        using var context = calls.Enter();
        var runner = new CappedRunner(clock);
        var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", "gemini")]);

        var (result, _) = await ScheduleAsync(["gemini", "opencode"], plan, clock, _ => runner,
            configure: o => (o.OpenCode.Enabled, o.OpenCode.Models) = (true, ["opencode/good-free"]));

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["gemini", "opencode"], runner.Requests.Select(r => r.Subtask.Worker));
        Assert.Equal(0, pauses);
    }

    /// <summary>Gemini stops at the cap of the job, as a worker with no free model left does.</summary>
    private sealed class CappedRunner(TimeProvider clock) : ISubtaskRunner
    {
        public List<SubtaskRunRequest> Requests { get; } = [];

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.Subtask.Worker != "gemini")
                return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", true, null, null));
            var limits = new FreeLimits();
            limits.Add(new FreeLimit("Gemini 4/4", clock.GetUtcNow().AddHours(3)));
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", false, limits.Settle(), null, PartialCommit: "abc"));
        }
    }

    [Fact]
    public async Task A_failed_sibling_ends_the_wait()
    {
        var clock = new HeldClock();
        var plan = new Plan(
        [
            new Subtask("A", "Title A", "Do A", [], [], "done", "solo"),
            new Subtask("B", "Title B", "Do B", [], [], "done", "solo"),
        ]);

        var (result, events) = await ScheduleAsync(["solo"], plan, clock, health => new SiblingsRunner(health, clock.Waiting));

        Assert.False(result.Succeeded);
        Assert.Equal("subtask B failed: boom", result.FailureReason);
        Assert.Equal("A", Assert.Single(Payloads<SubtaskWaiting>(events, JobEventTypes.SubtaskWaiting)).SubtaskId);
        Assert.Equal(
            new SubtaskSkipped("A", JobScheduler.NoWorkerWithQuota + QuotaFailure),
            Assert.Single(Payloads<SubtaskSkipped>(events, JobEventTypes.SubtaskSkipped)));
    }

    /// <param name="StartedAt">When each run started, counted from the start of the clock.</param>
    private sealed record Run(
        ScheduleResult Result, IReadOnlyList<SubtaskRunRequest> Requests, IReadOnlyList<TimeSpan> StartedAt,
        IReadOnlyList<SubtaskWaiting> Waits, JumpingClock Clock);

    /// <param name="failures">How many of the first runs fail with <paramref name="failure"/>.</param>
    private static async Task<Run> RunAsync(
        string[] workers, int failures, bool spentBefore = false, TimeSpan? readingSpentFor = null,
        string failure = QuotaFailure, Action<CapatazOptions>? configure = null)
    {
        var clock = new JumpingClock();
        QuotaRunner? runner = null;
        var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", workers[0])]);

        var (result, events) = await ScheduleAsync(
            workers, plan, clock, health => runner = new QuotaRunner(health, clock, failures, failure), spentBefore, readingSpentFor, configure);

        return new Run(result, runner!.Requests, runner.StartedAt, Payloads<SubtaskWaiting>(events, JobEventTypes.SubtaskWaiting), clock);
    }

    private static List<T> Payloads<T>(IEnumerable<TaskEvent> events, string type) =>
        events.Where(e => e.Type == type).Select(e => e.GetPayload<T>()).ToList();

    /// <param name="spentBefore">The circuit of the first worker is open for quota before the job.</param>
    /// <param name="readingSpentFor">
    /// How long the usage reading says the quota of the first worker is spent; the policy reads it, as for a job whose
    /// workers the router chose. Null = no reading, workers named in the request.
    /// </param>
    private static async Task<(ScheduleResult Result, List<TaskEvent> Events)> ScheduleAsync(
        string[] workers, Plan plan, TimeProvider clock, Func<IWorkerHealth, ISubtaskRunner> createRunner, bool spentBefore = false,
        TimeSpan? readingSpentFor = null, Action<CapatazOptions>? configure = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        configure?.Invoke(h.Options);
        h.Options.Workers[workers[0]] = new() { QuotaSource = workers[0] };
        var options = Options.Create(h.Options);
        var health = Build.WorkerHealthTracker(options, clock);
        if (spentBefore)
            health.RecordFailure(workers[0], QuotaFailure);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var signals = readingSpentFor is { } spentFor ? new SpentQuota(workers[0], clock, clock.GetUtcNow() + spentFor) : null;
        var catalog = Build.WorkerCatalog(registry, options, signals, health: health);
        var policy = Build.ModelPolicy(h.Store, options, h.Guard, catalog, health: health);
        var scheduler = Build.JobScheduler(
            createRunner(health), h.Store, h.Repair, h.Guard, policy, catalog, health, options: options, paths: h.Paths, time: clock);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Quais as pendencias?", configure: j => j with
        {
            Question = true,
            SkipPlan = true,
            AllowedWorkers = workers,
            Decision = signals is not null ? new RouteDecision(true, workers[0], null, null, false, "r", "rules") : null,
        });

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        return (result, await h.JobStreamEventsAsync(jobId));
    }

    /// <summary>Records each failure in the health of the worker, as the orchestrator does.</summary>
    private sealed class QuotaRunner(IWorkerHealth health, JumpingClock clock, int failures, string failure) : ISubtaskRunner
    {
        public List<SubtaskRunRequest> Requests { get; } = [];
        public List<TimeSpan> StartedAt { get; } = [];

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            StartedAt.Add(clock.Now - JumpingClock.Start);
            if (Requests.Count > failures)
                return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", true, null, null));
            health.RecordFailure(request.Subtask.Worker, failure, request.Model);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", false, failure, null, PartialCommit: "abc"));
        }
    }

    /// <summary>A runs out of quota once B runs too; B fails for its own reasons once A waits.</summary>
    private sealed class SiblingsRunner(IWorkerHealth health, Task waiting) : ISubtaskRunner
    {
        private readonly TaskCompletionSource _secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            if (request.Subtask.Id == "B")
            {
                _secondStarted.TrySetResult();
                await waiting.WaitAsync(TestTimeouts.Flow, ct);
                return new SubtaskOutcome("B", "t", false, "boom", null);
            }
            await _secondStarted.Task.WaitAsync(TestTimeouts.Flow, ct);
            health.RecordFailure(request.Subtask.Worker, QuotaFailure, request.Model);
            return new SubtaskOutcome("A", "t", false, QuotaFailure, null);
        }
    }

    private sealed class SpentQuota(string worker, TimeProvider clock, DateTimeOffset until) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals([new QuotaSignal(worker, clock.GetUtcNow() < until ? 100 : 0, "5h", null)], []));
    }

    /// <summary>A clock that stands still: a wait on it only ends when it is cancelled.</summary>
    private sealed class HeldClock : TimeProvider
    {
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Ends when the first wait starts.</summary>
        public Task Waiting => _waiting.Task;

        public override DateTimeOffset GetUtcNow() => JumpingClock.Start;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _waiting.TrySetResult();
            return new IdleTimer();
        }
    }

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A clock that jumps to the end of each wait instead of waiting.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Now { get; private set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Now += dueTime;
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new IdleTimer();
        }
    }
}
