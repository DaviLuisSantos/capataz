using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>
/// The repairs of one worker after one trigger: how often they worked and what a working one costs. <paramref name="Repo"/>
/// is the repository key of a per-repository arm (null for the global one); <paramref name="LastAt"/> when the latest
/// repair of the arm ended. Attempts and Successes are raw counts; the weighted ones (older repairs weigh less) are the
/// two trailing fields, and Rate and the Wilson interval are computed from them.
/// </summary>
public sealed record RepairArm(string Worker, string Trigger, int Rung, int Attempts, int Successes, double Rate,
    double WilsonLow, double WilsonHigh, double MeanCostUsd, double? CostPerSuccessUsd,
    string? Repo = null, DateTimeOffset? LastAt = null, double? WeightedAttempts = null, double? WeightedSuccesses = null)
{
    public double WAttempts => WeightedAttempts ?? Attempts;
    public double WSuccesses => WeightedSuccesses ?? Successes;
}

/// <summary>One finished repair attempt as the history sees it.</summary>
public sealed record RepairRun(string Worker, string Trigger, int Rung, bool Ok, double Cost, string? Repo = null, DateTimeOffset? At = null);

public interface IRepairStats
{
    Task<RepairHistory> GetAsync(CancellationToken ct);
}

/// <summary>What the recent repairs say about each worker and trigger.</summary>
public sealed class RepairHistory(IReadOnlyList<RepairArm> arms, int minRuns, double retestAfterDays = 0, TimeProvider? time = null)
{
    /// <summary>Weighted runs are fractions of a run: a tiny tolerance keeps "exactly minRuns fresh runs" enough.</summary>
    private const double Epsilon = 0.01;

    /// <summary>How much higher the chance of working must be for another worker to take the place of the planned one.</summary>
    private const double ClearMargin = 0.2;

    public static readonly RepairHistory Empty = new([], int.MaxValue);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public IReadOnlyList<RepairArm> Arms { get; } = arms;

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The arm of the repository when it has at least <c>minRuns</c> (weighted) runs, else the global one.</summary>
    private RepairArm? Find(string worker, string trigger, string? repo)
    {
        if (!string.IsNullOrWhiteSpace(repo))
        {
            var key = ArmStatistics.RepoKey(repo);
            var own = Arms.FirstOrDefault(a => a.Repo is not null && Same(a.Repo, key)
                && Same(a.Worker, worker) && a.Trigger == trigger);
            if (own is not null && own.WAttempts >= minRuns - Epsilon)
                return own;
        }

        return Arms.FirstOrDefault(a => a.Repo is null && Same(a.Worker, worker) && a.Trigger == trigger);
    }

    private (double N, double S, double Cost) Worker(string worker)
    {
        var own = Arms.Where(a => a.Repo is null && Same(a.Worker, worker)).ToList();
        var n = own.Sum(a => a.Attempts);
        var cost = n == 0 ? 0 : own.Sum(a => a.MeanCostUsd * a.Attempts) / n;
        return (own.Sum(a => a.WAttempts), own.Sum(a => a.WSuccesses), cost);
    }

    /// <summary>
    /// Enough runs after this trigger, and even the top of the Wilson interval is under one half: trying again is
    /// expected to fail. Without enough runs nothing is said, and once the latest repair is older than
    /// <c>Repair.RetestAfterDays</c> the worker gets another chance. With a <paramref name="repo"/> the arm of that
    /// repository counts when it has enough runs of its own.
    /// </summary>
    public bool CrediblyFails(string worker, string trigger, string? repo = null)
    {
        if (Find(worker, trigger, repo) is not { } arm || arm.WAttempts < minRuns - Epsilon || arm.WilsonHigh >= 0.5)
            return false;
        return retestAfterDays <= 0 || arm.LastAt is not { } last
            || _time.GetUtcNow() - last <= TimeSpan.FromDays(retestAfterDays);
    }

    /// <summary>
    /// Both workers have enough runs after this trigger and the candidate's chance of working is higher than the current
    /// one's by at least <c>ClearMargin</c>: it takes the attempt even though the current one does not credibly fail.
    /// </summary>
    public bool ClearlyBetter(string candidate, string current, string trigger, string? repo = null)
    {
        bool Judged(string worker) => Find(worker, trigger, repo) is { } arm && arm.WAttempts >= minRuns - Epsilon;

        return Judged(candidate) && Judged(current)
            && Probability(candidate, trigger, repo) - Probability(current, trigger, repo) >= ClearMargin;
    }

    /// <summary>
    /// The chance of a repair working: the worker's rate after this trigger (in the repository when it has runs enough),
    /// pulled to its rate over every trigger (worth two runs), itself started at one half.
    /// </summary>
    public double Probability(string worker, string trigger, string? repo = null)
    {
        var (n, s, _) = Worker(worker);
        var overall = (s + 1d) / (n + 2d);
        var arm = Find(worker, trigger, repo);
        return ((arm?.WSuccesses ?? 0) + 2 * overall) / ((arm?.WAttempts ?? 0) + 2);
    }

    /// <summary>The mean cost the worker reported per repair attempt, over every trigger; 0 without one.</summary>
    public double MeanCost(string worker) => Worker(worker).Cost;

    /// <summary>
    /// Expected cost of one working repair: the cost of an attempt over its chance of working. The cost is the mean the
    /// worker reported in its repairs, else <paramref name="nominalCostUsd"/> (a subscription reports none).
    /// </summary>
    public double CostPerSuccess(string worker, string trigger, double nominalCostUsd, string? repo = null)
    {
        var mean = Worker(worker).Cost;
        return (mean > 0 ? mean : nominalCostUsd) / Probability(worker, trigger, repo);
    }
}

/// <summary>
/// Reads the repair attempts of the last <c>Repair.HistoryDays</c> days. An attempt that ended for a reason that says
/// nothing about the worker's ability (no credit, cancelled, a provider quota or rate limit, infrastructure trouble,
/// context overflow, a run that got stuck) is left out. One taken off the branch later (<c>repair.undone</c>) did not work. The rest weigh less the older they are
/// (<c>Repair.HalfLifeDays</c>) and are also summed per repository. The reading is kept for a few minutes.
/// </summary>
public sealed class RepairStats(
    IEventStore store,
    IOptions<CapatazOptions> options,
    TimeProvider time) : IRepairStats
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
        var from = now.AddDays(-Math.Max(1, repair.HistoryDays));
        var events = await store.ReadByTypesAsync([JobEventTypes.RepairStarted, JobEventTypes.RepairFinished, JobEventTypes.RepairUndone],
            from, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);

        // The repository of a job comes from its JobCreated event, read once; a job may be older than the repairs it holds.
        var repos = new Dictionary<string, string>();
        if (events.Count > 0)
        {
            var created = await store.ReadByTypesAsync([JobEventTypes.JobCreated], from.AddDays(-7), DateTimeOffset.MaxValue, ct)
                .ConfigureAwait(false);
            foreach (var e in created)
            {
                if (e.GetPayload<JobCreated>().RepoPath is { Length: > 0 } path)
                    repos[e.JobId ?? e.TaskId] = ArmStatistics.RepoKey(path);
            }
        }

        var triggers = new Dictionary<(string, string, int, int), string>();
        var runs = new List<RepairRun>();
        // Per job, where in the runs its integration repairs that worked are, the latest on top.
        var standing = new Dictionary<string, Stack<int>>();
        foreach (var e in events)
        {
            var job = e.JobId ?? e.TaskId;
            if (e.Type == JobEventTypes.RepairStarted)
            {
                var started = e.GetPayload<RepairStarted>();
                triggers[(job, started.Target, started.Rung, started.Attempt)] = started.Trigger;
                continue;
            }

            if (e.Type == JobEventTypes.RepairUndone)
            {
                for (var left = e.GetPayload<RepairUndone>().Repairs;
                    left > 0 && standing.TryGetValue(job, out var stack) && stack.TryPop(out var i); left--)
                    runs[i] = runs[i] with { Ok = false };
                continue;
            }

            var finished = e.GetPayload<RepairFinished>();
            if (!finished.Succeeded && SaysNothingAboutTheWorker(finished.Reason))
                continue;
            // It fixed nothing: it said there was nothing to change, and no check confirmed it.
            if (finished is { Succeeded: true, Said: not null })
                continue;
            if (triggers.TryGetValue((job, finished.Target, finished.Rung, finished.Attempt), out var trigger))
            {
                if (finished.Succeeded && finished.Target == "integration")
                {
                    if (!standing.TryGetValue(job, out var stack))
                        standing[job] = stack = new Stack<int>();
                    stack.Push(runs.Count);
                }
                runs.Add(new RepairRun(finished.Worker, trigger, finished.Rung, finished.Succeeded, (double)(finished.CostUsd ?? 0),
                    repos.GetValueOrDefault(job), e.OccurredAt));
            }
        }

        var history = new RepairHistory(Summarize(runs, now, repair.HalfLifeDays), Math.Max(1, repair.MinRunsToJudge),
            repair.RetestAfterDays, _time);
        lock (_gate)
            _kept = (now, history);
        return history;
    }

    private static bool SaysNothingAboutTheWorker(string? reason)
    {
        if (reason == "cancelled" || WorkerFailures.SaysOutOfCredit(reason))
            return true;
        return FailureClassifier.Classify(reason).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited
            or FailureClass.ProviderAuthOrBilling or FailureClass.TransientInfra or FailureClass.ContextOverflow
            or FailureClass.StuckOrMaxSteps;
    }

    public static IReadOnlyList<RepairArm> Summarize(IEnumerable<(string Worker, string Trigger, int Rung, bool Ok, double Cost)> runs) =>
        Summarize(runs.Select(r => new RepairRun(r.Worker, r.Trigger, r.Rung, r.Ok, r.Cost)), DateTimeOffset.UtcNow, 0);

    /// <summary>
    /// One global arm per worker and trigger, then one per worker, trigger and repository for the runs that know theirs.
    /// A run weighs <c>2^(-age / halfLifeDays)</c> (1 without an age or a half-life).
    /// </summary>
    public static IReadOnlyList<RepairArm> Summarize(IEnumerable<RepairRun> runs, DateTimeOffset now, double halfLifeDays)
    {
        var all = runs.ToList();
        var global = Arms(all, r => (r.Worker.ToLowerInvariant(), r.Trigger, (string?)null), now, halfLifeDays);
        var perRepo = Arms(all.Where(r => !string.IsNullOrEmpty(r.Repo)).ToList(),
            r => (r.Worker.ToLowerInvariant(), r.Trigger, r.Repo), now, halfLifeDays);
        return [.. global, .. perRepo];
    }

    private static IEnumerable<RepairArm> Arms(List<RepairRun> runs, Func<RepairRun, (string Worker, string Trigger, string? Repo)> key,
        DateTimeOffset now, double halfLifeDays) =>
        runs.GroupBy(key)
            .OrderBy(g => g.Key.Worker, StringComparer.Ordinal).ThenBy(g => g.Key.Trigger, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Repo, StringComparer.Ordinal)
            .Select(g =>
            {
                var n = g.Count();
                var s = g.Count(r => r.Ok);
                double wn = 0, ws = 0;
                foreach (var r in g)
                {
                    var w = r.At is { } at ? ArmStatistics.Decay(now - at, halfLifeDays) : 1;
                    wn += w;
                    if (r.Ok)
                        ws += w;
                }

                var (low, high) = ArmStatistics.Wilson(ws, wn);
                var cost = g.Average(r => r.Cost);
                var last = g.Where(r => r.At is not null).Select(r => r.At).Max();
                return new RepairArm(g.Key.Worker, g.Key.Trigger, g.Max(r => r.Rung), n, s, wn <= 0 ? 0 : ws / wn, low, high, cost,
                    s == 0 ? null : g.Sum(r => r.Cost) / s, g.Key.Repo, last, wn, ws);
            });
}
