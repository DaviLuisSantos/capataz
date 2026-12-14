using Capataz.Core.Workers;

namespace Capataz.Core.Routing;

/// <summary>Continuous shadow price (lambda) of a provider's quota, and the helpers of the unified score (spec section 4, phases C and D).</summary>
public static class ShadowPriceCalculator
{
    /// <summary>Cost multiplier of an effort level; null or blank is the implicit default of the CLI/API.</summary>
    public static double EffortMultiplier(string? effort, MultidimensionalRoutingOptions o)
    {
        if (string.IsNullOrWhiteSpace(effort)) return o.ImplicitEffortMultiplier;
        return o.EffortMultipliers.TryGetValue(effort.Trim(), out var m) ? m : 1.0;
    }

    /// <summary>Idle perishable quota is cheap; below the warn level it is the base price; above it rises exponentially up to the avoid level.</summary>
    public static double SubscriptionLambda(double pacedPercent, double paceRatio, bool underPace, RouterOptions router)
    {
        var o = router.Multidimensional;
        if (underPace) return o.IdleShadowPrice;
        // Running ahead of the window's pace raises the price at every level, so the curve never drops at the warn level.
        var pace = 1 + 0.5 * Math.Max(0, paceRatio - 1.0);
        var warn = router.EffectiveWarnAtPercent;
        if (pacedPercent < warn) return o.BaseShadowPrice * pace;
        var t = (pacedPercent - warn) / Math.Max(1, router.AvoidAtPercent - warn);
        return o.BaseShadowPrice * pace * Math.Exp(o.ShadowSteepness * Math.Clamp(t, 0, 1));
    }

    public static QuotaPressureSnapshot ForSubscription(string provider, double effectiveUsedPercent, double pacedPercent,
        double elapsedFraction, bool underPace, DateTimeOffset? resetsAt, RouterOptions router)
    {
        // Without the window's reset or length (elapsed 0) the pace is unknown: neutral, not 5% of the window gone.
        var paceRatio = elapsedFraction > 0 ? effectiveUsedPercent / Math.Max(100.0 * elapsedFraction, 5.0) : 1.0;
        var lambda = SubscriptionLambda(pacedPercent, paceRatio, underPace, router);
        var soft = effectiveUsedPercent >= router.Multidimensional.CriticalReservePercent;
        return new QuotaPressureSnapshot(provider, WorkerBilling.Subscription, effectiveUsedPercent, pacedPercent,
            elapsedFraction, underPace, lambda, soft, resetsAt);
    }

    public static QuotaPressureSnapshot ForMoney(string provider, decimal spentMonthUsd, decimal outstandingUsd,
        decimal? monthlyBudgetUsd, double lambdaPerUsd, RouterOptions router)
    {
        var r = monthlyBudgetUsd is { } b && b > 0 ? (double)((spentMonthUsd + outstandingUsd) / b) : 0.0;
        var used = r * 100;
        var lambda = lambdaPerUsd * (1 + r * r);
        var soft = monthlyBudgetUsd is > 0 && used >= router.Multidimensional.CriticalReservePercent;
        return new QuotaPressureSnapshot(provider, WorkerBilling.Money, used, used, 0, false, lambda, soft, null);
    }

    public static QuotaPressureSnapshot ForFreeTier(
        string provider, double usedPercent, bool exhausted, DateTimeOffset? resetsAt, RouterOptions router)
    {
        var clamped = Math.Clamp(usedPercent, 0, 100);
        var o = router.Multidimensional;
        double lambda;
        if (exhausted || clamped >= 100.0)
            lambda = o.BaseShadowPrice * Math.Exp(o.ShadowSteepness);
        else if (clamped < 75.0)
            lambda = 0.0;
        else
        {
            var t = (clamped - 75.0) / 25.0;
            lambda = o.BaseShadowPrice * t * t;
        }
        var soft = exhausted || clamped >= 100.0;
        return new QuotaPressureSnapshot(provider, WorkerBilling.Free, clamped, clamped, 0, false, lambda, soft, resetsAt);
    }

    public static QuotaPressureSnapshot Unknown(string provider, WorkerBilling billing, RouterOptions router) =>
        new(provider, billing, 0, 0, 0, false, router.Multidimensional.BaseShadowPrice, false, null);

    /// <summary>Probabilities (sum 1) of the scores, for off-policy evaluation.</summary>
    public static IReadOnlyList<double> Softmax(IReadOnlyList<double> scores, double temperature = 0.1)
    {
        if (scores.Count == 0) return [];
        var t = temperature > 0 ? temperature : 0.1;
        var max = scores.Max();
        var exp = scores.Select(s => Math.Exp((s - max) / t)).ToArray();
        var sum = exp.Sum();
        return exp.Select(e => e / sum).ToArray();
    }
}
