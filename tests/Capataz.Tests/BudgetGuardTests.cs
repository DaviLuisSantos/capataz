using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class BudgetGuardTests
{
    // 2026-03-11 is a Wednesday; the week started on Monday 2026-03-09.
    private static readonly DateTimeOffset Now = UsageEnv.Utc(2026, 3, 11);

    private static BudgetGuard Guard(UsageEnv env, Action<BudgetOptions> configure)
    {
        var options = new CapatazOptions();
        configure(options.Budget);
        return Build.BudgetGuard(env.Store, Options.Create(options), env.Time);
    }

    private static async Task<List<TaskEvent>> EventsOfAsync(UsageEnv env, string jobId, string type) =>
        (await env.Store.ReadJobAsync(jobId)).Where(e => e.Type == type).ToList();

    private static async Task SeedClaudeCallsAsync(UsageEnv env, string jobId, DateTimeOffset at, int count)
    {
        var attempts = Enumerable.Range(0, count).Select(_ => UsageEnv.Lead(1, 1, 0m, 1)).ToArray();
        await env.PlanCreatedAsync(jobId, at, attempts);
        env.Time.Now = Now;
    }

    [Fact]
    public async Task Money_spent_counts_only_paid_workers_inside_the_period()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("a", "t0", "dsh", 10, 10, 0.30m, 100, UsageEnv.Utc(2026, 3, 10));
        await env.WorkerAsync("b", "t1", "dsh", 10, 10, 0.20m, 100, UsageEnv.Utc(2026, 3, 9));
        await env.WorkerAsync("c", "t2", "codex", 10, 10, 5m, 100, UsageEnv.Utc(2026, 3, 10));
        env.Time.Now = Now;
        var guard = Guard(env, _ => { });

        var spent = await guard.MoneySpentAsync(UsageEnv.Utc(2026, 3, 10), UsageEnv.Utc(2026, 3, 11), default);

        Assert.Equal(0.30m, spent);
    }

    [Fact]
    public async Task A_visual_review_counts_as_money_or_as_a_claude_call_of_its_provider()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        foreach (var (provider, cost) in new[] { ("gemini", 0.25m), ("claude", 0.10m) })
            await env.Store.AppendAsync("job", JobEventTypes.VisualFinished,
                new VisualFinished(new CriticReview(true, "", [], provider, 5, new TokenUsage(10, 0, 0, 5, 0), cost)), new EventScope("job", null));
        await env.Store.AppendAsync("job", JobEventTypes.VisualFinished, new VisualFinished(null, "skipped", true), new EventScope("job", null));

        var status = await Guard(env, _ => { }).GetStatusAsync(Now, default);

        Assert.Equal(0.25m, status.MoneySpentUsd);
        Assert.Equal(1, status.ClaudeCallsToday);
    }

    [Fact]
    public async Task Exceeding_the_money_limit_swaps_a_paid_worker_for_a_subscription_one()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.10m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 0.10m);

        var decision = await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], "j1", "s1", false, default);

        Assert.Equal(BudgetAction.Swap, decision.Action);
        Assert.Equal("codex", decision.Worker);
        Assert.Equal("budget_exceeded", decision.Reason);
        var blocked = Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>();
        Assert.Equal(new BudgetBlocked("money", 0.10m, 0.10m, "swapped", "dsh", "codex", "budget_exceeded"), blocked);
        Assert.True((await guard.GetStatusAsync(null, default)).MoneyBlocked);
    }

    [Fact]
    public async Task The_alternative_is_the_cheapest_subscription_worker_not_the_first_listed()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.10m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 0.10m);

        var decision = await guard.CheckWorkerAsync("dsh", ["dsh", "claude", "codex"], null, null, false, default);

        Assert.Equal(BudgetAction.Swap, decision.Action);
        Assert.Equal("codex", decision.Worker);
    }

    [Fact]
    public async Task Exceeding_the_money_limit_without_an_alternative_refuses()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.50m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 0.40m);

        var decision = await guard.CheckWorkerAsync("dsh", ["dsh"], "j1", null, false, default);

        Assert.Equal(BudgetAction.Refuse, decision.Action);
        Assert.Contains("budget_exceeded", decision.Reason);
        var blocked = Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>();
        Assert.Equal("refused", blocked.Action);
        Assert.Null(blocked.ToWorker);
    }

    [Fact]
    public async Task Without_a_job_the_guard_only_decides()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.50m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 0.40m);

        var decision = await guard.CheckWorkerAsync("dsh", ["dsh", "claude"], null, null, false, default);

        Assert.Equal(BudgetAction.Swap, decision.Action);
        Assert.Equal("claude", decision.Worker);
        Assert.Empty(await env.Store.ReadByTypesAsync([JobEventTypes.BudgetBlocked], DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
    }

    [Fact]
    public async Task Last_months_spend_and_subscription_workers_are_not_gated()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 5m, 100, UsageEnv.Utc(2026, 2, 20));
        await env.WorkerAsync("old", "t1", "codex", 10, 10, 5m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 1m);

        var dsh = await guard.CheckWorkerAsync("dsh", ["dsh", "codex"], null, null, false, default);
        var codex = await guard.CheckWorkerAsync("codex", ["codex"], null, null, false, default);
        var status = await guard.GetStatusAsync(null, default);

        Assert.Equal(BudgetAction.Allow, dsh.Action);
        Assert.Equal(BudgetAction.Allow, codex.Action);
        Assert.Equal(0m, status.MoneySpentUsd);
        Assert.Equal(5m, status.SubscriptionEquivalentUsd);
        Assert.Equal("2026-03", status.Month);
        Assert.False(status.MoneyBlocked);
    }

    [Fact]
    public async Task A_dsh_lead_spends_money_and_counts_toward_the_limit()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.PlanCreatedAsync("old", UsageEnv.Utc(2026, 3, 10),
            UsageEnv.Lead(1, 1, 0.12m, 1) with { Provider = "dsh" },
            UsageEnv.Lead(1, 1, 0.30m, 1) with { Provider = "codex" },
            UsageEnv.Lead(1, 1, 0.50m, 1) with { Provider = "claude" });
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 0.10m);

        var status = await guard.GetStatusAsync(null, default);
        var decision = await guard.CheckWorkerAsync("dsh", ["dsh"], null, null, false, default);

        Assert.Equal(0.12m, status.MoneySpentUsd);
        Assert.Equal(0.80m, status.SubscriptionEquivalentUsd);
        Assert.Equal(1, status.ClaudeCallsThisWeek);
        Assert.Equal(BudgetAction.Refuse, decision.Action);
    }

    [Fact]
    public async Task Force_does_not_lift_the_money_limit()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 1m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 1m);

        var decision = await guard.CheckWorkerAsync("dsh", ["dsh"], null, null, true, default);

        Assert.Equal(BudgetAction.Refuse, decision.Action);
    }

    [Fact]
    public async Task Warns_once_when_money_reaches_the_warn_fraction()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.85m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 1m);

        var first = await guard.CheckWorkerAsync("dsh", ["dsh"], "j1", "s1", false, default);
        var second = await guard.CheckWorkerAsync("dsh", ["dsh"], "j1", "s2", false, default);

        Assert.Equal(BudgetAction.Allow, first.Action);
        Assert.Equal(BudgetAction.Allow, second.Action);
        var warning = Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetWarning)).GetPayload<BudgetWarning>();
        Assert.Equal("money", warning.Kind);
        Assert.Equal(0.85m, warning.Used);
        Assert.Equal(1m, warning.Limit);
        Assert.Equal(0.85, warning.Fraction, 6);
    }

    [Fact]
    public async Task No_warning_below_the_warn_fraction()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 0.50m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.MonthlyMoneyUsd = 1m);

        await guard.CheckWorkerAsync("dsh", ["dsh"], "j1", "s1", false, default);

        Assert.Empty(await env.Store.ReadByTypesAsync([JobEventTypes.BudgetWarning], DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
    }

    private sealed class Usage(params ClaudeUsageWindow[] windows) : IUsageSource
    {
        public DateTimeOffset FetchedAt { get; set; } = Now;
        public ClaudeUsageWindow[]? Fresh { get; set; }
        public ClaudeUsageStatus? Peek() => new(windows, FetchedAt);

        public Task<ClaudeUsageStatus> GetAsync(CancellationToken ct)
        {
            (windows, FetchedAt) = (Fresh ?? windows, Now);
            return Task.FromResult(Peek()!);
        }
    }

    private static ClaudeUsageWindow Window(string kind, double used, string? scope = null, DateTimeOffset? resetsAt = null) =>
        new(kind, scope, used, resetsAt, null);

    private static BudgetGuard QuotaGuard(UsageEnv env, IUsageSource usage, double minRemaining = 10)
    {
        var options = new CapatazOptions();
        options.Router.MinRemainingPercent = minRemaining;
        return Build.BudgetGuard(env.Store, Options.Create(options), env.Time, claudeUsage: usage);
    }

    [Fact]
    public async Task Claude_is_refused_with_less_than_the_minimum_weekly_quota()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var guard = QuotaGuard(env, new Usage(Window("session", 20), Window("week", 91)));

        var refused = await guard.CheckClaudeCallAsync("j1", false, default);

        Assert.Equal(BudgetAction.Refuse, refused.Action);
        Assert.Contains("91% da janela semanal", refused.Reason);
        var blocked = Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>();
        Assert.Equal("claude_quota", blocked.Kind);
        // Claude asked for by the request still runs.
        Assert.Equal(BudgetAction.Allow, (await guard.CheckClaudeCallAsync("j1", true, default)).Action);
    }

    [Fact]
    public async Task Claude_runs_while_its_quota_is_above_the_minimum()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        // Neither a limit of one model nor a window that has already reset counts.
        var usage = new Usage(Window("week", 89), Window("week", 100, "Opus"), Window("session", 99, resetsAt: Now.AddMinutes(-1)));

        Assert.Equal(BudgetAction.Allow, (await QuotaGuard(env, usage).CheckClaudeCallAsync("j1", false, default)).Action);
        Assert.Equal(BudgetAction.Allow,
            (await QuotaGuard(env, new Usage(Window("week", 99)), 0).CheckClaudeCallAsync("j1", false, default)).Action);
    }

    [Fact]
    public async Task An_old_claude_reading_is_read_again_before_the_call()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var usage = new Usage(Window("week", 50)) { FetchedAt = Now.AddHours(-3), Fresh = [Window("week", 95)] };

        Assert.Equal(BudgetAction.Refuse, (await QuotaGuard(env, usage).CheckClaudeCallAsync(null, false, default)).Action);
    }

    [Fact]
    public async Task Daily_claude_limit_refuses_and_force_overrides()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await SeedClaudeCallsAsync(env, "old", UsageEnv.Utc(2026, 3, 11, 1), 2);
        await SeedClaudeCallsAsync(env, "older", UsageEnv.Utc(2026, 3, 10, 23), 5); // yesterday: not counted
        var guard = Guard(env, b => b.ClaudeCallsPerDay = 2);

        var refused = await guard.CheckClaudeCallAsync("j1", false, default);
        var forced = await guard.CheckClaudeCallAsync("j1", true, default);

        Assert.Equal(BudgetAction.Refuse, refused.Action);
        Assert.Contains("claude_day", refused.Reason);
        Assert.Equal(BudgetAction.Allow, forced.Action);
        var blocked = Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>();
        Assert.Equal(new BudgetBlocked("claude_day", 2, 2, "refused", null, null, "budget_exceeded"), blocked);

        var status = await guard.GetStatusAsync(null, default);
        Assert.Equal(2, status.ClaudeCallsToday);
        Assert.Equal(7, status.ClaudeCallsThisWeek);
        Assert.True(status.ClaudeBlocked);
    }

    [Fact]
    public async Task Weekly_claude_limit_counts_from_monday_and_ignores_the_previous_week()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await SeedClaudeCallsAsync(env, "sun", UsageEnv.Utc(2026, 3, 8, 23), 1); // previous week
        await SeedClaudeCallsAsync(env, "mon", UsageEnv.Utc(2026, 3, 9, 0), 2);
        await SeedClaudeCallsAsync(env, "tue", UsageEnv.Utc(2026, 3, 10, 9), 1);

        var below = await Guard(env, b => b.ClaudeCallsPerWeek = 4).CheckClaudeCallAsync(null, false, default);
        var at = await Guard(env, b => b.ClaudeCallsPerWeek = 3).CheckClaudeCallAsync("j1", false, default);

        Assert.Equal(BudgetAction.Allow, below.Action);
        Assert.Equal(BudgetAction.Refuse, at.Action);
        Assert.Contains("claude_week", at.Reason);
        Assert.Equal("claude_week", Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetBlocked)).GetPayload<BudgetBlocked>().Kind);
    }

    [Fact]
    public async Task Escalation_repairs_count_as_claude_calls_but_rung_one_does_not()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.RepairFinishedAsync("old", 1, "dsh", 1, 1, 0m, 1, UsageEnv.Utc(2026, 3, 11, 2));
        await env.RepairFinishedAsync("old", 2, "claude", 1, 1, 0m, 1, UsageEnv.Utc(2026, 3, 11, 3));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.ClaudeCallsPerDay = 2);

        Assert.Equal(1, (await guard.GetStatusAsync(null, default)).ClaudeCallsToday);
        Assert.Equal(BudgetAction.Allow, (await guard.CheckClaudeCallAsync(null, false, default)).Action);
    }

    [Fact]
    public async Task Router_calls_and_claude_workers_count_toward_the_claude_limit()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.JobCreatedAsync("routed", UsageEnv.Utc(2026, 3, 11, 1), UsageEnv.Lead(1, 1, 0m, 1));
        await env.JobCreatedAsync("rules", UsageEnv.Utc(2026, 3, 11, 2), null);
        await env.WorkerAsync("routed", "t0", "claude", 1, 1, 0m, 1, UsageEnv.Utc(2026, 3, 11, 3));
        await env.WorkerAsync("rules", "t1", "codex", 1, 1, 0m, 1, UsageEnv.Utc(2026, 3, 11, 4));
        env.Time.Now = Now;
        var guard = Guard(env, b => b.ClaudeCallsPerDay = 2);

        Assert.Equal(2, (await guard.GetStatusAsync(null, default)).ClaudeCallsToday);
        Assert.Equal(BudgetAction.Refuse, (await guard.CheckClaudeCallAsync(null, false, default)).Action);
    }

    [Fact]
    public async Task Warns_once_when_claude_calls_reach_the_warn_fraction()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await SeedClaudeCallsAsync(env, "old", UsageEnv.Utc(2026, 3, 11, 1), 4);
        var guard = Guard(env, b => b.ClaudeCallsPerDay = 5);

        Assert.Equal(BudgetAction.Allow, (await guard.CheckClaudeCallAsync("j1", false, default)).Action);
        Assert.Equal(BudgetAction.Allow, (await guard.CheckClaudeCallAsync("j1", false, default)).Action);

        var warning = Assert.Single(await EventsOfAsync(env, "j1", JobEventTypes.BudgetWarning)).GetPayload<BudgetWarning>();
        Assert.Equal(new BudgetWarning("claude_day", 4, 5, 0.8), warning);
    }

    [Fact]
    public async Task A_worker_configured_as_money_is_held_to_the_monthly_limit()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "extra", 10, 10, 1m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var options = new CapatazOptions();
        options.Budget.MonthlyMoneyUsd = 1m;
        options.Workers["extra"] = new WorkerEntryOptions { Billing = "money" };
        var guard = Build.BudgetGuard(env.Store, Options.Create(options), env.Time);

        var refused = await guard.CheckWorkerAsync("extra", ["extra", "dsh"], null, null, false, default);
        var swapped = await guard.CheckWorkerAsync("extra", ["extra", "codex"], null, null, false, default);

        Assert.Equal(BudgetAction.Refuse, refused.Action);
        Assert.Equal((BudgetAction.Swap, "codex"), (swapped.Action, swapped.Worker));
        Assert.Equal(1m, (await guard.GetStatusAsync(null, default)).MoneySpentUsd);
    }

    [Fact]
    public async Task A_name_listed_in_the_budget_options_wins_over_the_catalog_billing()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 1m, 100, UsageEnv.Utc(2026, 3, 5));
        env.Time.Now = Now;
        var options = new CapatazOptions();
        options.Budget.MonthlyMoneyUsd = 1m;
        options.Workers["codex"] = new WorkerEntryOptions { Billing = "money" };
        var guard = Build.BudgetGuard(env.Store, Options.Create(options), env.Time);

        // codex stays in the default SubscriptionWorkers list.
        Assert.Equal(BudgetAction.Allow, (await guard.CheckWorkerAsync("codex", ["codex"], null, null, false, default)).Action);
    }

    [Fact]
    public async Task Without_limits_everything_is_allowed()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await env.WorkerAsync("old", "t0", "dsh", 10, 10, 99m, 100, UsageEnv.Utc(2026, 3, 5));
        await SeedClaudeCallsAsync(env, "old2", UsageEnv.Utc(2026, 3, 11, 1), 50);
        var guard = Guard(env, _ => { });

        Assert.Equal(BudgetAction.Allow, (await guard.CheckWorkerAsync("dsh", ["dsh"], "j1", "s1", false, default)).Action);
        Assert.Equal(BudgetAction.Allow, (await guard.CheckClaudeCallAsync("j1", false, default)).Action);
        var status = await guard.GetStatusAsync(null, default);
        Assert.False(status.MoneyBlocked);
        Assert.False(status.ClaudeBlocked);
        Assert.Equal(99m, status.MoneySpentUsd);
    }
}
