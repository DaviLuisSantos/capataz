using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RoutingFailoverTests
{
    private const string QuotaFailure = "Third-party quota reached. Resets in 114h59m23s.";

    [Fact]
    public async Task Active_failover_skips_an_open_circuit_and_never_calls_the_repair_engine()
    {
        var sink = new CollectingSink();
        var (result, runner, h) = await RunAsync(
            workers: ["a", "b", "c"], open: ["b"], mode: RoutingModes.Active, sink: sink,
            failureOf: w => w == "a" ? QuotaFailure : null);

        await using (h)
        {
            Assert.True(result.Succeeded, result.FailureReason);
            Assert.Equal(["a", "c"], runner.Calls);
            Assert.Empty(h.Repair.Calls);
            var comparison = Assert.Single(sink.Items);
            Assert.True(comparison.Applied);
            Assert.Equal("Subtask", comparison.Action);
            Assert.Equal("c", comparison.SelectedWorker);
        }
    }

    [Fact]
    public async Task Active_failover_without_a_candidate_gives_up_and_records_the_block_reason()
    {
        var sink = new CollectingSink();
        var (result, runner, h) = await RunAsync(
            workers: ["a", "b"], open: ["b"], mode: RoutingModes.Active, sink: sink,
            failureOf: w => w == "a" ? QuotaFailure : null);

        await using (h)
        {
            Assert.False(result.Succeeded);
            Assert.Equal(["a"], runner.Calls);
            var comparison = Assert.Single(sink.Items);
            Assert.False(comparison.Applied);
            Assert.Null(comparison.SelectedWorker);
            Assert.Equal(RouteBlockReasons.NoAvailableWorker, comparison.BlockReason);
        }
    }

    [Fact]
    public async Task Active_failover_of_a_chat_never_leaves_the_workers_it_named()
    {
        var (result, runner, h) = await RunAsync(
            workers: ["a", "b"], open: [], mode: RoutingModes.Active, sink: new CollectingSink(),
            failureOf: w => w == "a" ? QuotaFailure : null, chatWith: "a");

        await using (h)
        {
            Assert.False(result.Succeeded);
            Assert.Equal(["a"], runner.Calls);
        }
    }

    [Fact]
    public async Task Shadow_failover_keeps_the_legacy_choice_and_records_the_comparison()
    {
        var sink = new CollectingSink();
        var (result, runner, h) = await RunAsync(
            workers: ["a", "b", "c"], open: ["b"], mode: RoutingModes.Shadow, sink: sink,
            failureOf: w => w == "a" ? QuotaFailure : null);

        await using (h)
        {
            Assert.True(result.Succeeded, result.FailureReason);
            Assert.Equal(["a", "c"], runner.Calls);
            var comparison = Assert.Single(sink.Items);
            Assert.False(comparison.Applied);
            Assert.Equal("c", comparison.LegacyWorker);
        }
    }

    [Fact]
    public async Task Without_fitted_weights_a_subscription_run_holds_the_default_points_scaled_by_effort()
    {
        var held = await HeldDuringRunAsync(RoutingModes.Active, effort: "high");

        var md = new CapatazOptions().Router.Multidimensional;
        Assert.Equal(md.DefaultFiveHourPoints * md.EffortMultipliers["high"], held.FiveHourPoints, 6);
        Assert.Equal(md.DefaultSevenDayPoints * md.EffortMultipliers["high"], held.SevenDayPoints, 6);
    }

    [Fact]
    public async Task The_default_hold_uses_the_implicit_multiplier_without_effort()
    {
        var held = await HeldDuringRunAsync(RoutingModes.Active, effort: null);

        var md = new CapatazOptions().Router.Multidimensional;
        Assert.Equal(md.DefaultFiveHourPoints * md.ImplicitEffortMultiplier, held.FiveHourPoints, 6);
    }

    [Fact]
    public async Task Legacy_mode_holds_no_default_points()
    {
        var held = await HeldDuringRunAsync(RoutingModes.Legacy, effort: "high");

        Assert.Equal(0, held.FiveHourPoints);
        Assert.Equal(0, held.SevenDayPoints);
    }

    private static async Task<QuotaEstimate> HeldDuringRunAsync(string mode, string? effort)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Router.Multidimensional.Mode = mode;
        var options = Options.Create(h.Options);
        var registry = new WorkerRegistry([(IWorker)new FakeWorker(new FakeWorkerOptions { Name = "codex" })]);
        var catalog = Build.WorkerCatalog(registry, options);
        var reservations = new QuotaReservations();
        QuotaEstimate? seen = null;
        var runner = new DelegateRunner(request =>
        {
            seen = reservations.OutstandingQuota(QuotaScopes.For(h.Options, "codex"));
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", true, null, null));
        });
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, new EffortPolicy(effort), catalog,
            options: options, reservations: reservations, paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Quais as pendencias?", configure: j => j with
        {
            Question = true,
            SkipPlan = true,
            AllowedWorkers = ["codex"],
        });
        var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", "codex")]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.NotNull(seen);
        return seen!;
    }

    private static async Task<(ScheduleResult Result, StubRunner Runner, CoreHarness Harness)> RunAsync(
        string[] workers, string[] open, string mode, CollectingSink sink, Func<string, string?> failureOf,
        string? chatWith = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        var h = await CoreHarness.CreateAsync();
        h.Options.Router.Multidimensional.Mode = mode;
        var options = Options.Create(h.Options);
        var health = new StubHealth(open);
        var registry = new WorkerRegistry(workers.Select(w => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = w })));
        var catalog = Build.WorkerCatalog(registry, options, health: health);
        var selector = Build.UnifiedRouteSelector(catalog, options, health: health);
        var runner = new StubRunner(failureOf);
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, catalog, health,
            options: options, selector: selector, shadowSink: sink, paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Corrija o bug", configure: j => j with
        {
            SkipPlan = true,
            Chat = chatWith is not null,
            AllowedWorkers = chatWith is null ? workers : [chatWith],
        });
        var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", workers[0])]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        return (result, runner, h);
    }

    private sealed class CollectingSink : IRouteShadowSink
    {
        public List<RouteShadowComparison> Items { get; } = [];

        public Task RecordAsync(RouteShadowComparison comparison, CancellationToken ct)
        {
            lock (Items)
                Items.Add(comparison);
            return Task.CompletedTask;
        }
    }

    private sealed class EffortPolicy(string? effort) : IModelPolicy
    {
        public Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct) =>
            Task.FromResult(new PolicyChoice(true, new RouteResolution(
                "subtask", request.PlannedWorker, null, effort, request.PlannedWorker, null, effort, RouteReasons.Plan)));
    }

    private sealed class DelegateRunner(Func<SubtaskRunRequest, Task<SubtaskOutcome>> run) : ISubtaskRunner
    {
        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct) => run(request);
    }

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

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Calls.Add(request.Subtask.Worker);
            var failure = failureOf(request.Subtask.Worker);
            return Task.FromResult(new SubtaskOutcome(request.Subtask.Id, "t", failure is null, failure, null));
        }
    }
}
