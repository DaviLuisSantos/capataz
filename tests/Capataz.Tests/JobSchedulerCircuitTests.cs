using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class JobSchedulerCircuitTests
{
    [Fact]
    public async Task Subtask_changes_worker_before_running_when_the_circuit_is_open()
    {
        var health = new StubHealth("dsh");

        var (result, runner) = await RunQuestionAsync(health, ["dsh", "codex"], _ => null);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["codex"], runner.Calls);
        Assert.Equal(RouteReasons.WorkerFallback, runner.LastRequest!.Route!.Reason);
    }

    [Fact]
    public async Task Open_circuit_does_not_leave_the_subtask_without_a_worker()
    {
        var health = new StubHealth("dsh", "codex");

        var (result, runner) = await RunQuestionAsync(health, ["dsh", "codex"], _ => null);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["dsh"], runner.Calls);
    }

    [Fact]
    public async Task Context_overflow_fails_over_only_to_a_larger_context_window()
    {
        var (result, runner) = await RunQuestionAsync(
            new StubHealth(), ["dsh", "codex", "big"],
            worker => worker == "dsh" ? "Worker exited with code 1: prompt is too long" : null,
            o =>
            {
                o.Workers["dsh"] = new() { MaxContextTokens = 100_000 };
                o.Workers["codex"] = new() { MaxContextTokens = 50_000 };
                o.Workers["big"] = new() { MaxContextTokens = 200_000 };
            });

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["dsh", "big"], runner.Calls);
    }

    private static async Task<(ScheduleResult Result, StubRunner Runner)> RunQuestionAsync(
        StubHealth health, string[] workers, Func<string, string?> failureOf, Action<Capataz.Core.CapatazOptions>? configure = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        configure?.Invoke(h.Options);
        var options = Microsoft.Extensions.Options.Options.Create(h.Options);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var catalog = new WorkerCatalog(registry, options, health: health);
        var runner = new StubRunner(failureOf);
        var scheduler = new JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, catalog, health);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Quais as pendencias?", configure: j => j with
        {
            Question = true,
            SkipPlan = true,
            AllowedWorkers = workers,
        });
        var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", workers[0])]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        return (result, runner);
    }

    /// <summary>The circuits of the named workers are open; nothing is ever recorded.</summary>
    private sealed class StubHealth(params string[] open) : IWorkerHealth
    {
        public bool IsAvailable(string worker, string? model = null) => !open.Contains(worker, StringComparer.OrdinalIgnoreCase);

        public WorkerHealthStatus GetStatus(string worker, string? model = null) =>
            new(worker, IsAvailable(worker, model), 0, null, null, model);

        public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker, model);

        public void RecordSuccess(string worker, string? model = null) { }

        public void RecordFailure(string worker, string reason, string? model = null) { }
    }

    private sealed class StubRunner(Func<string, string?> failureOf) : ISubtaskRunner
    {
        public List<string> Calls { get; } = [];
        public SubtaskRunRequest? LastRequest { get; private set; }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Calls.Add(request.Subtask.Worker);
            LastRequest = request;
            var failure = failureOf(request.Subtask.Worker);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", failure is null, failure, null));
        }
    }
}
