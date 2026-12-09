using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>The repairs of one worker after one trigger: how often they worked and what a working one costs.</summary>
public sealed record RepairArm(string Worker, string Trigger, int Rung, int Attempts, int Successes, double Rate,
    double WilsonLow, double WilsonHigh, double MeanCostUsd, double? CostPerSuccessUsd);

public interface IRepairStats
{
    Task<RepairHistory> GetAsync(CancellationToken ct);
}

/// <summary>What the recent repairs say about each worker and trigger.</summary>
public sealed class RepairHistory(IReadOnlyList<RepairArm> arms, int minRuns)
{
    public static readonly RepairHistory Empty = new([], int.MaxValue);

    public IReadOnlyList<RepairArm> Arms { get; } = arms;

    private RepairArm? Find(string worker, string trigger) => Arms.FirstOrDefault(a =>
        string.Equals(a.Worker, worker, StringComparison.OrdinalIgnoreCase) && a.Trigger == trigger);

    private (int N, int S, double Cost) Worker(string worker)
    {
        var own = Arms.Where(a => string.Equals(a.Worker, worker, StringComparison.OrdinalIgnoreCase)).ToList();
        var n = own.Sum(a => a.Attempts);
        return (n, own.Sum(a => a.Successes), n == 0 ? 0 : own.Sum(a => a.MeanCostUsd * a.Attempts) / n);
    }

    /// <summary>
    /// Enough runs after this trigger, and even the top of the Wilson interval is under one half: trying again is
    /// expected to fail. Without enough runs nothing is said.
    /// </summary>
    public bool CrediblyFails(string worker, string trigger) =>
        Find(worker, trigger) is { } arm && arm.Attempts >= minRuns && arm.WilsonHigh < 0.5;

    /// <summary>
    /// The chance of a repair working: the worker's rate after this trigger, pulled to its rate over every trigger
    /// (worth two runs), itself started at one half.
    /// </summary>
    public double Probability(string worker, string trigger)
    {
        var (n, s, _) = Worker(worker);
        var overall = (s + 1d) / (n + 2d);
        var arm = Find(worker, trigger);
        return ((arm?.Successes ?? 0) + 2 * overall) / ((arm?.Attempts ?? 0) + 2);
    }

    /// <summary>The mean cost the worker reported per repair attempt, over every trigger; 0 without one.</summary>
    public double MeanCost(string worker) => Worker(worker).Cost;

    /// <summary>
    /// Expected cost of one working repair: the cost of an attempt over its chance of working. The cost is the mean the
    /// worker reported in its repairs, else <paramref name="nominalCostUsd"/> (a subscription reports none).
    /// </summary>
    public double CostPerSuccess(string worker, string trigger, double nominalCostUsd)
    {
        var mean = Worker(worker).Cost;
        return (mean > 0 ? mean : nominalCostUsd) / Probability(worker, trigger);
    }
}

/// <summary>
/// Reads the repair attempts of the last <c>Repair.HistoryDays</c> days. An attempt that ended for a reason that says
/// nothing about the worker's ability (no credit, cancelled) is left out. The reading is kept for a few minutes.
/// </summary>
public sealed class RepairStats(IEventStore store, IOptions<CapatazOptions> options, TimeProvider? time = null) : IRepairStats
{
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private (DateTimeOffset At, RepairHistory History)? _kept;

    public async Task<RepairHistory> GetAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_kept is { } kept && now - kept.At < KeptFor)
                return kept.History;
        }

        var repair = options.Value.Repair;
        var events = await store.ReadByTypesAsync([JobEventTypes.RepairStarted, JobEventTypes.RepairFinished],
            now.AddDays(-Math.Max(1, repair.HistoryDays)), DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var triggers = new Dictionary<(string, string, int, int), string>();
        var runs = new List<(string Worker, string Trigger, int Rung, bool Ok, double Cost)>();
        foreach (var e in events)
        {
            if (e.Type == JobEventTypes.RepairStarted)
            {
                var started = e.GetPayload<RepairStarted>();
                triggers[(e.JobId ?? e.TaskId, started.Target, started.Rung, started.Attempt)] = started.Trigger;
                continue;
            }

            var finished = e.GetPayload<RepairFinished>();
            if (!finished.Succeeded && (finished.Reason == "cancelled" || WorkerFailures.SaysOutOfCredit(finished.Reason)))
                continue;
            if (triggers.TryGetValue((e.JobId ?? e.TaskId, finished.Target, finished.Rung, finished.Attempt), out var trigger))
                runs.Add((finished.Worker, trigger, finished.Rung, finished.Succeeded, (double)(finished.CostUsd ?? 0)));
        }

        var history = new RepairHistory(Summarize(runs), Math.Max(1, repair.MinRunsToJudge));
        lock (_gate)
            _kept = (now, history);
        return history;
    }

    public static IReadOnlyList<RepairArm> Summarize(IEnumerable<(string Worker, string Trigger, int Rung, bool Ok, double Cost)> runs) =>
        runs.GroupBy(r => (Worker: r.Worker.ToLowerInvariant(), r.Trigger))
            .OrderBy(g => g.Key.Worker, StringComparer.Ordinal).ThenBy(g => g.Key.Trigger, StringComparer.Ordinal)
            .Select(g =>
            {
                var n = g.Count();
                var s = g.Count(r => r.Ok);
                var (low, high) = ArmStatistics.Wilson(s, n);
                var cost = g.Average(r => r.Cost);
                return new RepairArm(g.Key.Worker, g.Key.Trigger, g.Max(r => r.Rung), n, s, (double)s / n, low, high, cost,
                    s == 0 ? null : g.Sum(r => r.Cost) / s);
            })
            .ToList();
}
