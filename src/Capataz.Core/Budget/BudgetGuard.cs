using System.Collections.Concurrent;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Budget;

public sealed class BudgetGuard(IEventStore store, IOptions<CapatazOptions> options, TimeProvider time) : IBudgetGuard
{
    private const string ExceededReason = "budget_exceeded";

    private static readonly string[] Types =
    [
        JobEventTypes.PlanCreated,
        JobEventTypes.PlanRejected,
        EventTypes.WorkerFinished,
        JobEventTypes.RepairFinished,
    ];

    // (kind, period key) pairs for which a warning has already been emitted.
    private readonly ConcurrentDictionary<(string Kind, string Period), bool> _warned = new();

    public async Task<BudgetDecision> CheckWorkerAsync(
        string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        // Subscription workers are never gated here, and the money limit is never lifted by `force`.
        if (budget.MonthlyMoneyUsd is not { } limit || !UsageCollector.IsMoneyWorker(budget, worker))
            return new BudgetDecision(BudgetAction.Allow, worker, null);

        var now = time.GetUtcNow();
        var usage = await LoadAsync(now, ct).ConfigureAwait(false);
        var spent = MonthSpent(usage, now, budget).Money;

        if (spent >= limit)
        {
            var alt = allowedWorkers.FirstOrDefault(w =>
                !string.Equals(w, worker, StringComparison.OrdinalIgnoreCase)
                && budget.SubscriptionWorkers.Contains(w, StringComparer.OrdinalIgnoreCase));
            if (alt is not null)
            {
                await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetBlocked,
                    new BudgetBlocked("money", spent, limit, "swapped", worker, alt, ExceededReason), ct).ConfigureAwait(false);
                return new BudgetDecision(BudgetAction.Swap, alt, ExceededReason);
            }
            await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetBlocked,
                new BudgetBlocked("money", spent, limit, "refused", worker, null, ExceededReason), ct).ConfigureAwait(false);
            return new BudgetDecision(BudgetAction.Refuse, worker,
                $"{ExceededReason}: monthly money limit of {limit} USD reached ({spent} USD spent)");
        }

        await WarnIfNeededAsync("money", now.UtcDateTime.ToString("yyyy-MM"), spent, limit, budget.WarnFraction, jobId, subtaskId, ct).ConfigureAwait(false);
        return new BudgetDecision(BudgetAction.Allow, worker, null);
    }

    public async Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        const string worker = "claude";
        if (force || (budget.ClaudeCallsPerDay is null && budget.ClaudeCallsPerWeek is null))
            return new BudgetDecision(BudgetAction.Allow, worker, null);

        var now = time.GetUtcNow();
        var usage = await LoadAsync(now, ct).ConfigureAwait(false);
        var (day, week) = ClaudeCalls(usage, now);

        var limits = new[]
        {
            (Kind: "claude_day", Used: day, Limit: budget.ClaudeCallsPerDay, Period: UsageCollector.DayStart(now).ToString("yyyy-MM-dd")),
            (Kind: "claude_week", Used: week, Limit: budget.ClaudeCallsPerWeek, Period: UsageCollector.WeekStart(now).ToString("yyyy-MM-dd")),
        };

        foreach (var l in limits)
        {
            if (l.Limit is not { } limit || l.Used < limit) continue;
            await EmitAsync(jobId, null, JobEventTypes.BudgetBlocked,
                new BudgetBlocked(l.Kind, l.Used, limit, "refused", null, null, ExceededReason), ct).ConfigureAwait(false);
            return new BudgetDecision(BudgetAction.Refuse, worker,
                $"{ExceededReason}: {l.Kind} limit of {limit} Claude calls reached ({l.Used} used)");
        }

        foreach (var l in limits)
        {
            if (l.Limit is { } limit)
                await WarnIfNeededAsync(l.Kind, l.Period, l.Used, limit, budget.WarnFraction, jobId, null, ct).ConfigureAwait(false);
        }
        return new BudgetDecision(BudgetAction.Allow, worker, null);
    }

    public async Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        var at = now ?? time.GetUtcNow();
        var usage = await LoadAsync(at, ct).ConfigureAwait(false);
        var (money, subscription) = MonthSpent(usage, at, budget);
        var (day, week) = ClaudeCalls(usage, at);

        var moneyBlocked = budget.MonthlyMoneyUsd is { } ml && money >= ml;
        var claudeBlocked = (budget.ClaudeCallsPerDay is { } d && day >= d)
                            || (budget.ClaudeCallsPerWeek is { } w && week >= w);
        return new BudgetStatus(
            at.UtcDateTime.ToString("yyyy-MM"),
            money, budget.MonthlyMoneyUsd, subscription,
            day, budget.ClaudeCallsPerDay,
            week, budget.ClaudeCallsPerWeek,
            moneyBlocked, claudeBlocked);
    }

    private async Task<List<UsageRecord>> LoadAsync(DateTimeOffset now, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        var from = UsageCollector.MonthStart(now);
        var week = UsageCollector.WeekStart(now);
        if (week < from) from = week;
        var events = await store.ReadByTypesAsync(Types, from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], from.AddDays(-2), DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        return UsageCollector.Collect(events, started, budget);
    }

    private static (decimal Money, decimal Subscription) MonthSpent(List<UsageRecord> usage, DateTimeOffset now, BudgetOptions budget)
    {
        var start = UsageCollector.MonthStart(now);
        var end = start.AddMonths(1);
        decimal money = 0, sub = 0;
        foreach (var u in usage.Where(u => u.At >= start && u.At < end))
        {
            if (u.IsMoney) money += u.CostUsd; else sub += u.CostUsd;
        }
        return (money, sub);
    }

    private static (int Day, int Week) ClaudeCalls(List<UsageRecord> usage, DateTimeOffset now)
    {
        var dayStart = UsageCollector.DayStart(now);
        var weekStart = UsageCollector.WeekStart(now);
        var day = usage.Count(u => u.IsClaudeCall && u.At >= dayStart && u.At < dayStart.AddDays(1));
        var week = usage.Count(u => u.IsClaudeCall && u.At >= weekStart && u.At < weekStart.AddDays(7));
        return (day, week);
    }

    private async Task WarnIfNeededAsync(
        string kind, string period, decimal used, decimal limit, double warnFraction, string? jobId, string? subtaskId, CancellationToken ct)
    {
        var fraction = limit <= 0 ? 1.0 : (double)(used / limit);
        if (fraction < warnFraction || jobId is null) return;
        if (!_warned.TryAdd((kind, period), true)) return;
        await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetWarning,
            new BudgetWarning(kind, used, limit, fraction), ct).ConfigureAwait(false);
    }

    private async Task EmitAsync<T>(string? jobId, string? subtaskId, string type, T payload, CancellationToken ct)
    {
        if (jobId is null) return;
        await store.AppendAsync(jobId, type, payload, new EventScope(jobId, subtaskId), ct).ConfigureAwait(false);
    }
}
