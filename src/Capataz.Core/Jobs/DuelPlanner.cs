using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>When a job becomes a duel, and what a finished duel says.</summary>
public static class DuelPlanner
{
    public const string TaskKind = "change";

    /// <summary>
    /// The two contestants (the chosen worker, then an idle-quota one of another model family), or null when the job stays
    /// as it was: duels off, the draw (<paramref name="draw"/>, in [0, 1)) above the rate, or no idle-quota worker of
    /// another family among <paramref name="eligible"/>. A worker's quota is idle when every window it has is under pace.
    /// </summary>
    public static IReadOnlyList<WorkerEntry>? Pick(
        DuelOptions options, IReadOnlyList<WorkerEntry> eligible, WorkerEntry chosen, IReadOnlyList<QuotaSignal> quotas, double draw)
    {
        if (!options.Enabled || options.Rate <= 0 || draw >= options.Rate || chosen.Direct)
            return null;

        var family = ModelFamilies.Of(chosen, null);
        var rival = eligible
            .Where(w => !w.Direct && !string.Equals(w.Name, chosen.Name, StringComparison.OrdinalIgnoreCase))
            .Where(w => !string.Equals(ModelFamilies.Of(w, null), family, StringComparison.OrdinalIgnoreCase))
            .Where(w => IdleQuota(w, quotas))
            .OrderBy(w => w.CostRank)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return rival is null ? null : [chosen, rival];
    }

    /// <summary>A subscription worker whose every quota window would leave quota unused at its reset.</summary>
    public static bool IdleQuota(WorkerEntry worker, IReadOnlyList<QuotaSignal> quotas)
    {
        if (worker.Billing != WorkerBilling.Subscription || worker.QuotaSource is not { } source)
            return false;
        var own = quotas.Where(q => string.Equals(q.Worker, worker.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (own.Count == 0)
            own = quotas.Where(q => string.Equals(q.Worker, source, StringComparison.OrdinalIgnoreCase)).ToList();
        return own.Count > 0 && own.All(q => q.UnderPace);
    }

    /// <summary>
    /// The comparison the arbiter's verdict makes between the two contestants; null without a winner, or when the other
    /// one did not really run (no changes, never started: that says nothing about the worker).
    /// </summary>
    public static DuelRecorded? Result(RaceFinished finished)
    {
        if (finished.Winner is not { } winnerId || finished.Entries.Count != 2)
            return null;
        var winner = finished.Entries.FirstOrDefault(e => e.SubtaskId == winnerId);
        var loser = finished.Entries.FirstOrDefault(e => e.SubtaskId != winnerId);
        if (winner is null || loser is null || loser.Status is RaceStatuses.NoChanges or RaceStatuses.NotRun
            || string.Equals(winner.Worker, loser.Worker, StringComparison.OrdinalIgnoreCase))
            return null;
        return new DuelRecorded(winner.Worker, loser.Worker, TaskKind, finished.Reason, finished.Layer);
    }
}
