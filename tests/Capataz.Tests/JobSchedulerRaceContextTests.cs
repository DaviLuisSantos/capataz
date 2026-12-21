using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class JobSchedulerRaceContextTests
{
    private const string Overflow = "Worker exited with code 1: prompt is too long";
    private const string BuildFailed = "build failed: error CS1002";

    [Fact]
    public async Task Race_contestant_that_overflows_its_context_is_not_failed_over()
    {
        var run = await RunAsync(["a", "b", "big"], raceSize: 2, failureOf: w => w == "a" ? Overflow : null,
            configure: o =>
            {
                o.Workers["a"] = new() { MaxContextTokens = 100_000 };
                o.Workers["big"] = new() { MaxContextTokens = 400_000 };
            });

        Assert.False(run.Result.Succeeded);
        Assert.Equal(["a", "b"], run.Runner.Calls.Order().ToArray());
        Assert.Equal(["race-2"], run.Result.Completed);
    }

    [Fact]
    public async Task Without_a_race_the_same_overflow_fails_over_to_a_larger_window()
    {
        var run = await RunAsync(["a", "b", "big"], raceSize: null, failureOf: w => w == "a" ? Overflow : null,
            configure: o =>
            {
                o.Workers["a"] = new() { MaxContextTokens = 100_000 };
                o.Workers["b"] = new() { MaxContextTokens = 50_000 };
                o.Workers["big"] = new() { MaxContextTokens = 400_000 };
            },
            subtaskWorkers: ["a"]);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Contains("big", run.Runner.Calls);
    }

    [Fact]
    public async Task Race_contestant_with_a_failed_build_is_not_repaired()
    {
        var run = await RunAsync(["a", "b"], raceSize: 2, failureOf: w => w == "a" ? BuildFailed : null);

        Assert.False(run.Result.Succeeded);
        Assert.Empty(run.Repair.Calls);
        Assert.Equal(["a", "b"], run.Runner.Calls.Order().ToArray());
    }

    [Fact]
    public async Task Without_a_race_a_failed_build_goes_to_repair()
    {
        var run = await RunAsync(["a", "b"], raceSize: null, failureOf: w => w == "a" ? BuildFailed : null, subtaskWorkers: ["a"]);

        Assert.Single(run.Repair.Calls);
    }

    [Fact]
    public async Task Race_contestant_is_not_swapped_before_running_even_when_its_window_is_too_small()
    {
        var run = await RunAsync(["a", "b", "big"], raceSize: 2, failureOf: _ => null, promptTokens: 30_000, autoWorkers: true,
            configure: o =>
            {
                o.Workers["a"] = new() { MaxContextTokens = 40_000 };
                o.Workers["big"] = new() { MaxContextTokens = 400_000 };
            });

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(["a", "b"], run.Runner.Calls.Order().ToArray());
    }

    [Fact]
    public async Task Auto_worker_too_small_for_the_prompt_is_swapped_before_running()
    {
        var run = await RunAsync(["a", "b", "big"], raceSize: null, failureOf: _ => null, promptTokens: 30_000, autoWorkers: true,
            configure: o =>
            {
                o.Workers["a"] = new() { MaxContextTokens = 40_000 };
                o.Workers["b"] = new() { MaxContextTokens = 40_000 };
                o.Workers["big"] = new() { MaxContextTokens = 400_000 };
            },
            subtaskWorkers: ["a"]);

        Assert.True(run.Result.Succeeded, run.Result.FailureReason);
        Assert.Equal(["big"], run.Runner.Calls);
        Assert.Equal(RouteReasons.WorkerFallback, run.Runner.LastRequest!.Route!.Reason);
    }

    [Fact]
    public async Task Worker_named_by_the_request_is_not_swapped_for_size()
    {
        var run = await RunAsync(["a", "big"], raceSize: null, failureOf: _ => null, promptTokens: 30_000, autoWorkers: false,
            configure: o =>
            {
                o.Workers["a"] = new() { MaxContextTokens = 40_000 };
                o.Workers["big"] = new() { MaxContextTokens = 400_000 };
            },
            subtaskWorkers: ["a"]);

        Assert.Equal(["a"], run.Runner.Calls);
    }

    [Fact]
    public async Task Size_swap_requires_a_larger_window_than_the_current_one()
    {
        var run = await RunAsync(["a", "other"], raceSize: null, failureOf: _ => null, promptTokens: 30_000, autoWorkers: true,
            configure: o =>
            {
                o.Workers["a"] = new() { MaxContextTokens = 40_000 };
                o.Workers["other"] = new() { MaxContextTokens = 35_000 };
            },
            subtaskWorkers: ["a"]);

        Assert.Equal(["a"], run.Runner.Calls);
    }

    [Fact]
    public async Task Repro_flag_of_the_job_reaches_the_subtask_request()
    {
        var withFlag = await RunAsync(["a"], raceSize: null, failureOf: _ => null, reproTest: true, subtaskWorkers: ["a"]);
        var without = await RunAsync(["a"], raceSize: null, failureOf: _ => null, subtaskWorkers: ["a"]);

        Assert.True(withFlag.Runner.LastRequest!.ReproTest);
        Assert.False(without.Runner.LastRequest!.ReproTest);
    }

    private sealed record Run(ScheduleResult Result, StubRunner Runner, FakeRepairEngine Repair);

    private static async Task<Run> RunAsync(
        string[] workers, int? raceSize, Func<string, string?> failureOf, Action<CapatazOptions>? configure = null,
        int? promptTokens = null, bool autoWorkers = false, bool reproTest = false, string[]? subtaskWorkers = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        configure?.Invoke(h.Options);
        var options = Microsoft.Extensions.Options.Options.Create(h.Options);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var catalog = Build.WorkerCatalog(registry, options);
        var runner = new StubRunner(failureOf);
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, catalog, options: options, paths: h.Paths);

        var plan = raceSize is { } n
            ? new Plan(Enumerable.Range(1, n)
                .Select(i => new Subtask($"race-{i}", $"Race {i}", "Do it", [], [], "done", workers[i - 1]))
                .ToList())
            : new Plan(subtaskWorkers!.Select((w, i) => new Subtask($"s{i + 1}", "Title", "Do it", [], [], "done", w)).ToList());
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Corrigir o bug", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = workers,
            Race = raceSize,
            PromptTokens = promptTokens,
            ReproTest = reproTest,
            Decision = autoWorkers ? new RouteDecision(false, workers[0], null, null, false, "r", "rules") : null,
        });

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        return new Run(result, runner, h.Repair);
    }

    private sealed class StubRunner(Func<string, string?> failureOf) : ISubtaskRunner
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        public SubtaskRunRequest? LastRequest { get; private set; }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            lock (_calls)
            {
                _calls.Add(request.Subtask.Worker);
                LastRequest = request;
            }
            var failure = failureOf(request.Subtask.Worker);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", failure is null, failure, null));
        }
    }
}
