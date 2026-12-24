using Capataz.Core;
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
        var run = await RunAsync(["solo"], failures: 0, spentBefore: true, configure: o => o.Admission.MaxWaitHours = 1);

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

    private sealed record Run(
        ScheduleResult Result, IReadOnlyList<SubtaskRunRequest> Requests, IReadOnlyList<SubtaskWaiting> Waits, JumpingClock Clock);

    /// <param name="failures">How many of the first runs fail for quota.</param>
    /// <param name="spentBefore">The quota of the first worker is spent before the job, whose workers the router chose.</param>
    private static async Task<Run> RunAsync(
        string[] workers, int failures, bool spentBefore = false, Action<CapatazOptions>? configure = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        configure?.Invoke(h.Options);
        h.Options.Workers[workers[0]] = new() { QuotaSource = workers[0] };
        var options = Options.Create(h.Options);
        var clock = new JumpingClock();
        var health = Build.WorkerHealthTracker(options, clock);
        if (spentBefore)
            health.RecordFailure(workers[0], QuotaFailure);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var catalog = Build.WorkerCatalog(registry, options, spentBefore ? new SpentQuota(workers[0]) : null, health: health);
        var policy = Build.ModelPolicy(h.Store, options, h.Guard, catalog, health: health);
        var runner = new QuotaRunner(health, failures);
        var scheduler = Build.JobScheduler(
            runner, h.Store, h.Repair, h.Guard, policy, catalog, health, options: options, paths: h.Paths, time: clock);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Quais as pendencias?", configure: j => j with
        {
            Question = true,
            SkipPlan = true,
            AllowedWorkers = workers,
            Decision = spentBefore ? new RouteDecision(true, workers[0], null, null, false, "r", "rules") : null,
        });
        var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", workers[0])]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        var waits = (await h.JobStreamEventsAsync(jobId))
            .Where(e => e.Type == JobEventTypes.SubtaskWaiting)
            .Select(e => e.GetPayload<SubtaskWaiting>())
            .ToList();
        return new Run(result, runner.Requests, waits, clock);
    }

    /// <summary>Records each failure in the health of the worker, as the orchestrator does.</summary>
    private sealed class QuotaRunner(IWorkerHealth health, int failures) : ISubtaskRunner
    {
        public List<SubtaskRunRequest> Requests { get; } = [];

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Requests.Count > failures)
                return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", true, null, null));
            health.RecordFailure(request.Subtask.Worker, QuotaFailure, request.Model);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", false, QuotaFailure, null, PartialCommit: "abc"));
        }
    }

    private sealed class SpentQuota(string worker) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals([new QuotaSignal(worker, 100, "5h", null)], []));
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
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
