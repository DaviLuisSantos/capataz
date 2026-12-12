using System.Collections.Concurrent;
using System.Globalization;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Budget;

public sealed class BudgetGuard(
    IEventStore store, IOptions<CapatazOptions> options, TimeProvider time,
    IQuotaReservations? reservations = null, RateLimitTelemetry? telemetry = null, IQuotaWeights? quotaWeights = null,
    IUsageSource? claudeUsage = null) : IBudgetGuard
{
    private const string ExceededReason = "budget_exceeded";
    private const string WindowReason = "janela de assinatura";
    private static readonly TimeSpan EstimateHistory = TimeSpan.FromDays(30);
    private static readonly TimeSpan EstimateCacheFor = TimeSpan.FromSeconds(60);

    // (kind, period key) pairs for which a warning has already been emitted.
    private readonly ConcurrentDictionary<(string Kind, string Period), bool> _warned = new();
    private readonly ConcurrentDictionary<string, (decimal Value, DateTimeOffset ExpiresAt)> _estimates =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<BudgetDecision> CheckWorkerAsync(
        string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        if (!UsageCollector.IsMoneyWorker(options.Value, worker))
            return await CheckSubscriptionWindowAsync(worker, allowedWorkers, jobId, subtaskId, ct).ConfigureAwait(false);

        // The money limit is never lifted by `force`.
        if (budget.MonthlyMoneyUsd is not { } limit)
            return new BudgetDecision(BudgetAction.Allow, worker, null);

        var now = time.GetUtcNow();
        var usage = await LoadAsync(now, ct).ConfigureAwait(false);
        var spent = MonthSpent(usage, now).Money;

        // Runs already in flight and this one are not in the event log yet: they count against the same headroom.
        var pending = 0m;
        if (reservations is not null)
        {
            pending = reservations.Outstanding(QuotaScopes.Money)
                      + await EstimateCostAsync(worker, ct).ConfigureAwait(false);
        }
        var projected = spent + pending;

        if (projected >= limit)
        {
            var alt = AlternativeSubscriptionWorker(worker, allowedWorkers);
            if (alt is not null)
            {
                await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetBlocked,
                    new BudgetBlocked("money", projected, limit, "swapped", worker, alt, ExceededReason), ct).ConfigureAwait(false);
                return new BudgetDecision(BudgetAction.Swap, alt, ExceededReason);
            }
            await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetBlocked,
                new BudgetBlocked("money", projected, limit, "refused", worker, null, ExceededReason), ct).ConfigureAwait(false);
            var detail = pending > 0 ? $"{spent} USD spent, {pending} USD reserved" : $"{spent} USD spent";
            return new BudgetDecision(BudgetAction.Refuse, worker,
                $"{ExceededReason}: monthly money limit of {limit} USD reached ({detail})");
        }

        await WarnIfNeededAsync("money", now.UtcDateTime.ToString("yyyy-MM"), spent, limit, budget.WarnFraction, jobId, subtaskId, ct).ConfigureAwait(false);
        return new BudgetDecision(BudgetAction.Allow, worker, null);
    }

    private string? AlternativeSubscriptionWorker(string worker, IReadOnlyList<string> allowedWorkers) =>
        allowedWorkers
            .Where(w => !string.Equals(w, worker, StringComparison.OrdinalIgnoreCase)
                        && !UsageCollector.IsMoneyWorker(options.Value, w))
            .OrderBy(w => WorkerDefaults.Resolve(w, options.Value).CostRank)
            .FirstOrDefault();

    /// <summary>
    /// A subscription worker whose provider reports a 5h or 7d window at or above the threshold is treated as exhausted.
    /// Without telemetry, or for a source that reports nothing, the worker is allowed.
    /// </summary>
    private async Task<BudgetDecision> CheckSubscriptionWindowAsync(
        string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, CancellationToken ct)
    {
        var allow = new BudgetDecision(BudgetAction.Allow, worker, null);
        var source = telemetry is null ? null : WorkerDefaults.Resolve(worker, options.Value).QuotaSource;
        if (source is null || telemetry!.Latest(source) is not { } snapshot)
            return allow;

        var now = time.GetUtcNow();
        var threshold = options.Value.Budget.SubscriptionWindowThreshold;
        var five = LiveUtilization(snapshot.FiveHourUtilization, snapshot.FiveHourResetsAt, now);
        var seven = LiveUtilization(snapshot.SevenDayUtilization, snapshot.SevenDayResetsAt, now);
        // With fitted token weights, the runs in flight and this one count against the same windows.
        if (reservations is not null && quotaWeights is not null && options.Value.Budget.QuotaWeightsFitted)
        {
            var held = QuotaScopes.HeldQuota(reservations, options.Value, source);
            QuotaEstimate? own = null;
            try
            {
                own = await quotaWeights.EstimateAsync(worker, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // The reservations already held still count.
            }
            five += (held.FiveHourPoints + (own?.FiveHourPoints ?? 0)) / 100;
            seven += (held.SevenDayPoints + (own?.SevenDayPoints ?? 0)) / 100;
        }
        var utilization = Math.Max(five, seven);
        if (utilization < threshold)
            return allow;

        var used = (decimal)utilization;
        var limit = (decimal)threshold;
        var alt = AlternativeSubscriptionWorker(worker, allowedWorkers);
        if (alt is not null)
        {
            await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetBlocked,
                new BudgetBlocked("subscription_window", used, limit, "swapped", worker, alt, WindowReason), ct).ConfigureAwait(false);
            return new BudgetDecision(BudgetAction.Swap, alt, WindowReason);
        }
        await EmitAsync(jobId, subtaskId, JobEventTypes.BudgetBlocked,
            new BudgetBlocked("subscription_window", used, limit, "refused", worker, null, WindowReason), ct).ConfigureAwait(false);
        return new BudgetDecision(BudgetAction.Refuse, worker,
            $"{WindowReason}: {source} window at {utilization:P0} (limit {threshold:P0})");
    }

    /// <summary>A reading whose window has already reset is stale and counts as empty.</summary>
    private static double LiveUtilization(double? utilization, DateTimeOffset? resetsAt, DateTimeOffset now) =>
        utilization is { } u && (resetsAt is null || resetsAt > now) ? u : 0;

    /// <summary>Average <c>EstimatedCostUsd</c> of the worker's finished runs over the last 30 days; 0 without history.</summary>
    public async Task<decimal> EstimateCostAsync(string worker, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_estimates.TryGetValue(worker, out var cached) && cached.ExpiresAt > now)
            return cached.Value;

        var from = now - EstimateHistory;
        var finished = await store.ReadByTypesAsync([EventTypes.WorkerFinished], from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], from.AddDays(-2), DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var costs = UsageCollector.Collect(finished, started, options.Value)
            .Where(u => u.Role == UsageRole.Worker && string.Equals(u.Worker, worker, StringComparison.OrdinalIgnoreCase))
            .Select(u => u.CostUsd)
            .ToList();
        var estimate = costs.Count == 0 ? 0m : costs.Average();

        _estimates[worker] = (estimate, now + EstimateCacheFor);
        return estimate;
    }

    public async Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        const string worker = "claude";
        if (force)
            return new BudgetDecision(BudgetAction.Allow, worker, null);

        // The floor of the catalog (Router:MinRemainingPercent) also holds for the calls that are not a worker's run:
        // router, lead, critic, advisor and the last repair rung.
        var floor = 100 - options.Value.Router.MinRemainingPercent;
        if (floor < 100 && await MostUsedClaudeWindowAsync(ct).ConfigureAwait(false) is { } window && window.UsedPercent >= floor)
        {
            await EmitAsync(jobId, null, JobEventTypes.BudgetBlocked,
                new BudgetBlocked("claude_quota", (decimal)window.UsedPercent, (decimal)floor, "refused", null, null, WindowReason), ct)
                .ConfigureAwait(false);
            return new BudgetDecision(BudgetAction.Refuse, worker, string.Create(CultureInfo.InvariantCulture,
                $"Claude sem cota: {window.UsedPercent:0.#}% da janela {(window.Kind == "week" ? "semanal" : "de 5 h")} usado (limite de {floor:0.#}%)"));
        }

        if (budget.ClaudeCallsPerDay is null && budget.ClaudeCallsPerWeek is null)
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

    /// <summary>
    /// The most used window shared by every Claude model, with what the runs in flight hold; null without a reading,
    /// which never stops a call.
    /// </summary>
    private async Task<ClaudeUsageWindow?> MostUsedClaudeWindowAsync(CancellationToken ct)
    {
        if (claudeUsage is null)
            return null;
        try
        {
            var now = time.GetUtcNow();
            if (await claudeUsage.RecentAsync(now, ct).ConfigureAwait(false) is not { } status)
                return null;
            var held = reservations is null ? null : QuotaScopes.HeldQuota(reservations, options.Value, "claude");
            return status.Windows
                .Where(w => w.Scope is null && (w.ResetsAt is null || w.ResetsAt > now))
                .Select(w => held is null ? w : w.Kind switch
                {
                    "session" => w with { UsedPercent = w.UsedPercent + held.FiveHourPoints },
                    "week" => w with { UsedPercent = w.UsedPercent + held.SevenDayPoints },
                    _ => w,
                })
                .MaxBy(w => w.UsedPercent);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        var at = now ?? time.GetUtcNow();
        var usage = await LoadAsync(at, ct).ConfigureAwait(false);
        var (money, subscription, byProvider) = MonthSpent(usage, at);
        var (day, week) = ClaudeCalls(usage, at);

        var moneyBlocked = budget.MonthlyMoneyUsd is { } ml && money >= ml;
        var claudeBlocked = (budget.ClaudeCallsPerDay is { } d && day >= d)
                            || (budget.ClaudeCallsPerWeek is { } w && week >= w);
        return new BudgetStatus(
            at.UtcDateTime.ToString("yyyy-MM"),
            money, budget.MonthlyMoneyUsd, subscription,
            day, budget.ClaudeCallsPerDay,
            week, budget.ClaudeCallsPerWeek,
            moneyBlocked, claudeBlocked,
            MoneyByProvider: byProvider);
    }

    public async Task<decimal> MoneySpentAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var events = await store.ReadByTypesAsync(UsageCollector.UsageTypes, from, to, ct).ConfigureAwait(false);
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], from.AddDays(-2), to, ct).ConfigureAwait(false);
        return UsageCollector.Collect(events, started, options.Value)
            .Where(u => u.IsMoney && u.At >= from && u.At < to)
            .Sum(u => u.CostUsd);
    }

    private async Task<List<UsageRecord>> LoadAsync(DateTimeOffset now, CancellationToken ct)
    {
        var from = UsageCollector.MonthStart(now);
        var week = UsageCollector.WeekStart(now);
        if (week < from) from = week;
        var events = await store.ReadByTypesAsync(UsageCollector.UsageTypes, from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], from.AddDays(-2), DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        return UsageCollector.Collect(events, started, options.Value);
    }

    private static (decimal Money, decimal Subscription, IReadOnlyList<ProviderSpend> ByProvider) MonthSpent(
        List<UsageRecord> usage, DateTimeOffset now)
    {
        var start = UsageCollector.MonthStart(now);
        var end = start.AddMonths(1);
        decimal money = 0, sub = 0;
        var providers = new Dictionary<string, (decimal Spent, int Calls)>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in usage.Where(u => u.At >= start && u.At < end))
        {
            if (u.IsMoney)
            {
                money += u.CostUsd;
                var key = string.IsNullOrEmpty(u.Provider) ? "unknown" : u.Provider;
                var prev = providers.GetValueOrDefault(key);
                providers[key] = (prev.Spent + u.CostUsd, prev.Calls + 1);
            }
            else
            {
                sub += u.CostUsd;
            }
        }
        var byProvider = providers
            .OrderByDescending(p => p.Value.Spent)
            .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ProviderSpend(p.Key, p.Value.Spent, p.Value.Calls))
            .ToList();
        return (money, sub, byProvider);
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
