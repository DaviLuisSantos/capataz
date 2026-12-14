using Capataz.Core.Jobs;

namespace Capataz.Core.Workers;

/// <param name="Simple">Whether the task is simple: true puts the <see cref="WorkerEntry.SimpleOnly"/> workers first, false
/// puts them last, null (not known) ignores the flag.</param>
public sealed record RankContext(ModelPrice? DshPrice = null, DateTimeOffset? At = null, IWorkerHealth? Health = null,
    IReadOnlyList<QuotaSignal>? Quotas = null, bool PreferIdle = false, bool PreferNonDirect = true, bool PlanSkipSignals = false,
    bool? Simple = null, IReadOnlyList<string>? Order = null, bool LeadIsFree = false);

/// <summary>The one order in which workers are preferred; it ranks, it never removes.</summary>
public static class ProviderRanking
{
    public const int LeadPlanPenalty = 40;

    /// <summary>CostRank times the peak multiplier (only for "dsh"), plus the lead-plan penalty for a worker that needs a plan.</summary>
    public static double EffectiveCost(WorkerEntry worker, RankContext ctx)
    {
        double cost = worker.CostRank;
        if (string.Equals(worker.Name, "dsh", StringComparison.OrdinalIgnoreCase) && ctx.DshPrice is { } price)
            cost *= (double)PriceCalculator.PeakMultiplier(price, ctx.At ?? DateTimeOffset.UtcNow);
        if (worker.NeedsPlan && !ctx.PlanSkipSignals && !ctx.LeadIsFree)
            cost += LeadPlanPenalty;
        return cost;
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

    public static IReadOnlyList<WorkerEntry> Rank(IEnumerable<WorkerEntry> candidates, RankContext ctx)
    {
        var quotas = ctx.Quotas ?? [];
        var order = ctx.Order;
        int Position(WorkerEntry w)
        {
            if (order is null)
                return 0;
            for (var i = 0; i < order.Count; i++)
            {
                if (string.Equals(order[i], w.Name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return int.MaxValue;
        }

        return candidates
            .OrderBy(w => ctx.PreferNonDirect && w.Direct ? 1 : 0)
            .ThenBy(w => ctx.Health?.IsAvailable(w.Name) == false ? 1 : 0)
            .ThenBy(Position)
            .ThenBy(w => ctx.Simple is { } simple && w.SimpleOnly != simple ? 1 : 0)
            .ThenBy(w => ctx.Simple == true && w.Billing == WorkerBilling.Free ? 0 : 1)
            .ThenBy(w => ctx.PreferIdle && IdleQuota(w, quotas) ? 0 : 1)
            .ThenBy(w => EffectiveCost(w, ctx))
            .ThenBy(w => w.Billing == WorkerBilling.Money ? 1 : 0)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
