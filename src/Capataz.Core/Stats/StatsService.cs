using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

internal enum UsageRole { Lead, Worker, Escalation }

/// <summary>One paid-or-subscription call extracted from the event log.</summary>
internal sealed record UsageRecord(
    UsageRole Role,
    string Worker,
    bool IsMoney,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long DurationMs,
    DateTimeOffset At,
    bool IsClaudeCall);

/// <summary>Turns usage-bearing events into <see cref="UsageRecord"/>s; shared by the stats service and the budget guard.</summary>
internal static class UsageCollector
{
    public static readonly string[] UsageTypes =
    [
        JobEventTypes.PlanCreated,
        JobEventTypes.PlanRejected,
        EventTypes.WorkerFinished,
        JobEventTypes.RepairFinished,
    ];

    public const string LeadName = "lead";

    public static bool IsMoneyWorker(BudgetOptions budget, string worker) =>
        budget.MoneyWorkers.Contains(worker, StringComparer.OrdinalIgnoreCase);

    public static List<UsageRecord> Collect(IEnumerable<TaskEvent> events, IEnumerable<TaskEvent> started, BudgetOptions budget)
    {
        var startedByTask = new Dictionary<string, List<(int Seq, string Worker)>>();
        foreach (var s in started.Where(e => e.Type == EventTypes.WorkerStarted).OrderBy(e => e.Id))
        {
            if (!startedByTask.TryGetValue(s.TaskId, out var list))
                startedByTask[s.TaskId] = list = [];
            list.Add((s.Seq, s.GetPayload<WorkerStarted>().Worker));
        }

        var records = new List<UsageRecord>();
        foreach (var e in events.OrderBy(e => e.Id))
        {
            switch (e.Type)
            {
                case JobEventTypes.PlanCreated:
                    foreach (var u in e.GetPayload<PlanCreated>().Attempts)
                        records.Add(Lead(u, e.OccurredAt));
                    break;
                case JobEventTypes.PlanRejected:
                    foreach (var u in e.GetPayload<PlanRejected>().Attempts)
                        records.Add(Lead(u, e.OccurredAt));
                    break;
                case EventTypes.WorkerFinished:
                {
                    var p = e.GetPayload<WorkerFinished>();
                    var worker = "unknown";
                    if (startedByTask.TryGetValue(e.TaskId, out var list))
                    {
                        foreach (var (seq, name) in list)
                            if (seq < e.Seq) worker = name;
                    }
                    records.Add(Make(UsageRole.Worker, worker, p.Tokens, p.EstimatedCostUsd, p.DurationMs, e.OccurredAt, false, budget));
                    break;
                }
                case JobEventTypes.RepairFinished:
                {
                    var p = e.GetPayload<RepairFinished>();
                    var role = p.Rung >= 2 ? UsageRole.Escalation : UsageRole.Worker;
                    records.Add(Make(role, p.Worker, p.Tokens, p.CostUsd, p.DurationMs, e.OccurredAt, p.Rung >= 2, budget));
                    break;
                }
            }
        }
        return records;
    }

    private static UsageRecord Lead(LeadUsage u, DateTimeOffset at) =>
        new(UsageRole.Lead, LeadName, false, u.Tokens?.InputTokens ?? 0, u.Tokens?.OutputTokens ?? 0, u.CostUsd ?? 0m, u.DurationMs, at, true);

    private static UsageRecord Make(UsageRole role, string worker, TokenUsage? tokens, decimal? cost, long durationMs, DateTimeOffset at, bool claudeCall, BudgetOptions budget) =>
        new(role, worker, IsMoneyWorker(budget, worker), tokens?.InputTokens ?? 0, tokens?.OutputTokens ?? 0, cost ?? 0m, durationMs, at, claudeCall);

    public static DateTimeOffset MonthStart(DateTimeOffset now) =>
        new(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));

    public static DateTimeOffset DayStart(DateTimeOffset now) =>
        new(DateTime.SpecifyKind(now.UtcDateTime.Date, DateTimeKind.Utc));

    /// <summary>Monday 00:00 UTC of the week containing <paramref name="now"/>.</summary>
    public static DateTimeOffset WeekStart(DateTimeOffset now)
    {
        var day = DayStart(now);
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }
}

public sealed class StatsService(IEventStore store, IOptions<CapatazOptions> options) : IStatsService
{
    private static readonly string[] EventTypesRead =
    [
        ..UsageCollector.UsageTypes,
        JobEventTypes.JobCompleted,
        JobEventTypes.JobFailed,
    ];

    public async Task<StatsReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var budget = options.Value.Budget;
        var events = await store.ReadByTypesAsync(EventTypesRead, from, to, ct).ConfigureAwait(false);
        // The worker.started of a finished task may precede the range slightly.
        var started = await store.ReadByTypesAsync([EventTypes.WorkerStarted], from.AddDays(-2), to, ct).ConfigureAwait(false);

        var usage = UsageCollector.Collect(events, started, budget);

        var completedByDay = new Dictionary<string, int>();
        var approved = 0;
        var failed = 0;
        foreach (var e in events)
        {
            if (e.Type == JobEventTypes.JobCompleted)
            {
                if (e.GetPayload<JobCompleted>().PlanOnly) continue;
                approved++;
            }
            else if (e.Type == JobEventTypes.JobFailed)
            {
                failed++;
            }
            else continue;
            var key = DateKey(e.OccurredAt);
            completedByDay[key] = completedByDay.GetValueOrDefault(key) + 1;
        }

        var jobs = approved + failed;
        var byWorker = usage
            .GroupBy(u => u.Worker, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new WorkerStats(g.Key, UsageCollector.IsMoneyWorker(budget, g.Key), Sum(g)))
            .ToList();

        var days = usage.Select(u => DateKey(u.At)).Concat(completedByDay.Keys).Distinct().Order(StringComparer.Ordinal);
        var byDay = days
            .Select(d => new DayStats(d, Sum(usage.Where(u => DateKey(u.At) == d)), completedByDay.GetValueOrDefault(d)))
            .ToList();

        return new StatsReport(
            from, to, jobs, approved,
            jobs == 0 ? 0 : (double)approved / jobs,
            Sum(usage),
            new RoleStats(
                Sum(usage.Where(u => u.Role == UsageRole.Lead)),
                Sum(usage.Where(u => u.Role == UsageRole.Worker)),
                Sum(usage.Where(u => u.Role == UsageRole.Escalation))),
            byWorker,
            byDay);
    }

    private static string DateKey(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd");

    private static Totals Sum(IEnumerable<UsageRecord> records)
    {
        long input = 0, output = 0, duration = 0;
        decimal money = 0, sub = 0;
        var calls = 0;
        foreach (var r in records)
        {
            input += r.InputTokens;
            output += r.OutputTokens;
            duration += r.DurationMs;
            if (r.IsMoney) money += r.CostUsd; else sub += r.CostUsd;
            calls++;
        }
        return new Totals(input, output, new CostPair(money, sub), duration, calls);
    }
}
