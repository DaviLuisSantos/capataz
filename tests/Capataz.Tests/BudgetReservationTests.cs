using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class BudgetReservationTests
{
    // 2026-03-11 is a Wednesday.
    private static readonly DateTimeOffset Now = UsageEnv.Utc(2026, 3, 11);

    private static BudgetGuard Guard(
        UsageEnv env, Action<CapatazOptions> configure, IQuotaReservations? reservations = null, RateLimitTelemetry? telemetry = null)
    {
        var options = new CapatazOptions();
        configure(options);
        return Build.BudgetGuard(env.Store, Options.Create(options), env.Time, reservations, telemetry);
    }

    // ---- QuotaReservations ----

    [Fact]
    public void Concurrent_reservations_in_a_scope_add_up()
    {
        var reservations = new QuotaReservations();

        var a = reservations.Reserve("money", "dsh", 0.30m);
        var b = reservations.Reserve("money", "dsh", 0.20m);
        reservations.Reserve("sub:claude", "claude", 5m);

        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(0.50m, reservations.Outstanding("money"));
        Assert.Equal(5m, reservations.Outstanding("sub:claude"));
        Assert.Equal(0m, reservations.Outstanding("other"));
    }

    [Fact]
    public async Task Reservations_made_from_many_threads_are_all_counted_and_all_released()
    {
        var reservations = new QuotaReservations();

        var held = await Task.WhenAll(Enumerable.Range(0, 200)
            .Select(_ => Task.Run(() => reservations.Reserve("money", "dsh", 0.01m))));
        Assert.Equal(2.00m, reservations.Outstanding("money"));

        await Task.WhenAll(held.Select(r => Task.Run(() => reservations.Release(r))));
        Assert.Equal(0m, reservations.Outstanding("money"));
    }

    [Fact]
    public void Release_gives_the_amount_back_and_is_idempotent()
    {
        var reservations = new QuotaReservations();
        var a = reservations.Reserve("money", "dsh", 0.30m);
        reservations.Reserve("money", "dsh", 0.20m);

        reservations.Release(a);
        reservations.Release(a);

        Assert.Equal(0.20m, reservations.Outstanding("money"));
    }

    // ---- BudgetGuard ----

    [Fact]
    public async Task The_limit_counting_reservations_and_the_estimate_swaps_the_worker()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.04m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var reservations = new QuotaReservations();
        var guard = Guard(env, o => o.Budget.MonthlyMoneyUsd = 0.10m, reservations);

        // 0.04 spent + 0.04 estimate: still under the limit.
        Assert.Equal(BudgetAction.Allow, (await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], "j1", "s1", false, default)).Action);

        // Another run in flight holds 0.07: 0.04 + 0.07 + 0.04 is over it.
        reservations.Reserve(QuotaScopes.Money, "dsh", 0.07m);
        var decision = await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], "j1", "s1", false, default);

        Assert.Equal(BudgetAction.Swap, decision.Action);
        Assert.Equal("codex", decision.Worker);
        Assert.Equal("budget_exceeded", decision.Reason);
        var blocked = Assert.Single((await env.Store.ReadJobAsync("j1")).Where(e => e.Type == JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>();
        Assert.Equal("swapped", blocked.Action);
    }

    [Fact]
    public async Task Releasing_the_reservation_lets_the_worker_through_again()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.04m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var reservations = new QuotaReservations();
        var held = reservations.Reserve(QuotaScopes.Money, "dsh", 0.07m);
        var guard = Guard(env, o => o.Budget.MonthlyMoneyUsd = 0.10m, reservations);

        Assert.Equal(BudgetAction.Swap, (await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], null, null, false, default)).Action);

        reservations.Release(held);

        Assert.Equal(BudgetAction.Allow, (await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], null, null, false, default)).Action);
    }

    [Fact]
    public async Task Without_reservations_only_the_spent_amount_counts()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.08m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, o => o.Budget.MonthlyMoneyUsd = 0.10m);

        Assert.Equal(BudgetAction.Allow, (await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], null, null, false, default)).Action);
    }

    [Fact]
    public async Task The_estimate_is_the_average_cost_of_the_workers_runs_and_is_cached_for_a_minute()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.02m, 100, UsageEnv.Utc(2026, 3, 5));
        await env.WorkerAsync("old", "t1", "dsh", 10, 10, 0.04m, 100, UsageEnv.Utc(2026, 3, 6));
        await env.WorkerAsync("old", "t2", "claude", 10, 10, 9m, 100, UsageEnv.Utc(2026, 3, 6));
        await env.WorkerAsync("old", "t3", "dsh", 10, 10, 1m, 100, UsageEnv.Utc(2026, 1, 1)); // older than 30 days
        env.Time.Now = Now;
        var guard = Guard(env, _ => { });

        Assert.Equal(0.03m, await guard.EstimateCostAsync("dsh", default));
        Assert.Equal(0m, await guard.EstimateCostAsync("never-ran", default));

        await env.WorkerAsync("old", "t4", "dsh", 10, 10, 0.12m, 100, UsageEnv.Utc(2026, 3, 10));
        env.Time.Now = Now.AddSeconds(30);
        Assert.Equal(0.03m, await guard.EstimateCostAsync("dsh", default));

        env.Time.Now = Now.AddSeconds(61);
        Assert.Equal(0.06m, await guard.EstimateCostAsync("dsh", default));
    }

    [Fact]
    public async Task A_subscription_window_above_the_threshold_swaps_the_worker()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var telemetry = new RateLimitTelemetry();
        telemetry.Report(new RateLimitSnapshot("codex", 0.96, 0.10, Now.AddHours(1), Now.AddDays(3), Now));
        var guard = Guard(env, _ => { }, telemetry: telemetry);

        var decision = await guard.CheckWorkerAsync("codex", ["codex", "claude"], "j1", "s1", false, default);

        Assert.Equal(BudgetAction.Swap, decision.Action);
        Assert.Equal("claude", decision.Worker);
        Assert.Contains("janela de assinatura", decision.Reason);
        var blocked = Assert.Single((await env.Store.ReadJobAsync("j1")).Where(e => e.Type == JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>();
        Assert.Equal(("swapped", "codex", "claude"), (blocked.Action, blocked.FromWorker, blocked.ToWorker));
    }

    [Fact]
    public async Task The_seven_day_window_counts_too_and_without_an_alternative_the_call_is_refused()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var telemetry = new RateLimitTelemetry();
        telemetry.Report(new RateLimitSnapshot("codex", 0.10, 0.99, Now.AddHours(1), Now.AddDays(3), Now));
        var guard = Guard(env, _ => { }, telemetry: telemetry);

        var decision = await guard.CheckWorkerAsync("codex", ["codex"], null, null, false, default);

        Assert.Equal(BudgetAction.Refuse, decision.Action);
        Assert.Contains("janela de assinatura", decision.Reason);
    }

    [Fact]
    public async Task A_subscription_window_below_the_threshold_without_telemetry_or_already_reset_is_allowed()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var telemetry = new RateLimitTelemetry();
        telemetry.Report(new RateLimitSnapshot("codex", 0.50, 0.50, Now.AddHours(1), Now.AddDays(3), Now));
        telemetry.Report(new RateLimitSnapshot("claude", 0.99, 0.99, Now.AddHours(-1), Now.AddDays(-1), Now.AddDays(-2)));

        Assert.Equal(BudgetAction.Allow,
            (await Guard(env, _ => { }, telemetry: telemetry).CheckWorkerAsync("codex", ["codex", "claude"], null, null, false, default)).Action);
        // Both windows of the stale reading have reset.
        Assert.Equal(BudgetAction.Allow,
            (await Guard(env, _ => { }, telemetry: telemetry).CheckWorkerAsync("claude", ["codex", "claude"], null, null, false, default)).Action);
        // No telemetry at all.
        Assert.Equal(BudgetAction.Allow,
            (await Guard(env, _ => { }).CheckWorkerAsync("codex", ["codex", "claude"], null, null, false, default)).Action);
    }

    // ---- JobScheduler ----

    private sealed class StubPolicy : IModelPolicy
    {
        public Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct) =>
            Task.FromResult(new PolicyChoice(true, new RouteResolution(
                "subtask", request.PlannedWorker, null, null, request.PlannedWorker, null, null, RouteReasons.Plan)));
    }

    private sealed class UnusedRepair : IRepairEngine
    {
        public Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct) =>
            throw new InvalidOperationException("repair is not expected");
    }

    private sealed class DelegateRunner(Func<SubtaskRunRequest, Task<SubtaskOutcome>> run) : ISubtaskRunner
    {
        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct) => run(request);
    }

    private static Subtask S(string id, string worker) => new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], [], "done", worker);

    private static JobCreated Job(params string[] workers) => new("repo", "prompt", null, null, workers, "main", "abc", false);

    private static SubtaskOutcome Ok(SubtaskRunRequest r) => new(r.Subtask.Id, "t", true, null, "abc");

    [Fact]
    public async Task The_scheduler_holds_a_reservation_for_each_run_in_flight_and_releases_it_afterwards()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.05m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var reservations = new QuotaReservations();
        var guard = Guard(env, o => o.Budget.MonthlyMoneyUsd = 100m, reservations);

        var started = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new System.Collections.Concurrent.ConcurrentBag<decimal>();
        var bothSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async request =>
        {
            if (Interlocked.Increment(ref started) == 2)
                bothStarted.TrySetResult();
            await bothStarted.Task;
            seen.Add(reservations.Outstanding(QuotaScopes.Money));
            if (seen.Count == 2)
                bothSeen.TrySetResult();
            await bothSeen.Task;
            return Ok(request);
        });
        var scheduler = Build.JobScheduler(runner, env.Store, new UnusedRepair(), guard, new StubPolicy(),
            options: Options.Create(new CapatazOptions()), reservations: reservations, paths: env.Paths);

        var result = await scheduler.RunAsync("j1", new Plan([S("A", "dsh"), S("B", "dsh")]), Job("dsh"), 60, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal([0.10m, 0.10m], seen.Order());
        Assert.Equal(0m, reservations.Outstanding(QuotaScopes.Money));
    }

    [Fact]
    public async Task The_scheduler_releases_the_reservation_when_the_runner_throws()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.05m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var reservations = new QuotaReservations();
        var guard = Guard(env, o => o.Budget.MonthlyMoneyUsd = 100m, reservations);

        decimal during = -1;
        var runner = new DelegateRunner(request =>
        {
            during = reservations.Outstanding(QuotaScopes.Money);
            throw new InvalidOperationException("boom");
        });
        var scheduler = Build.JobScheduler(runner, env.Store, new UnusedRepair(), guard, new StubPolicy(),
            options: Options.Create(new CapatazOptions()), reservations: reservations, paths: env.Paths);

        var result = await scheduler.RunAsync("j1", new Plan([S("A", "dsh")]), Job("dsh"), 60, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Succeeded);
        Assert.Contains("boom", result.FailureReason);
        Assert.Equal(0.05m, during);
        Assert.Equal(0m, reservations.Outstanding(QuotaScopes.Money));
    }

    [Fact]
    public async Task The_scheduler_releases_the_reservation_when_the_run_is_cancelled()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.05m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var reservations = new QuotaReservations();
        var guard = Guard(env, o => o.Budget.MonthlyMoneyUsd = 100m, reservations);
        using var cts = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async request =>
        {
            running.TrySetResult();
            await Task.Delay(Timeout.Infinite, cts.Token);
            return Ok(request);
        });
        var scheduler = Build.JobScheduler(runner, env.Store, new UnusedRepair(), guard, new StubPolicy(),
            options: Options.Create(new CapatazOptions()), reservations: reservations, paths: env.Paths);

        var run = scheduler.RunAsync("j1", new Plan([S("A", "dsh")]), Job("dsh"), 60, cts.Token);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0.05m, reservations.Outstanding(QuotaScopes.Money));
        await cts.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Cancelled);
        Assert.Equal(0m, reservations.Outstanding(QuotaScopes.Money));
    }
}
