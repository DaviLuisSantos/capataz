using Capataz.Core;
using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class RoutingShadowPriceTests
{
    private static readonly RouterOptions Router = new();
    private static MultidimensionalRoutingOptions M => Router.Multidimensional;

    [Fact]
    public void Idle_quota_gets_the_idle_price()
    {
        var s = ShadowPriceCalculator.ForSubscription("claude", 10, 10, 0.5, underPace: true, null, Router);
        Assert.Equal(M.IdleShadowPrice, s.ShadowPrice, 6);
        Assert.False(s.SoftBlockedForUnprotected);
    }

    [Fact]
    public void Nominal_quota_gets_the_base_price()
    {
        var s = ShadowPriceCalculator.ForSubscription("claude", 40, 40, 0.5, underPace: false, null, Router);
        Assert.Equal(M.BaseShadowPrice, s.ShadowPrice, 6);
    }

    [Fact]
    public void Faster_than_pace_raises_the_price_below_warn()
    {
        // used 60 at 50% elapsed: ratio 1.2 -> base * 1.1
        var s = ShadowPriceCalculator.ForSubscription("claude", 60, 60, 0.5, false, null, Router);
        Assert.Equal(M.BaseShadowPrice * 1.1, s.ShadowPrice, 6);
    }

    [Fact]
    public void Price_grows_exponentially_from_warn_to_avoid()
    {
        var warn = Router.EffectiveWarnAtPercent;
        var atWarn = ShadowPriceCalculator.SubscriptionLambda(warn, 1, false, Router);
        var mid = ShadowPriceCalculator.SubscriptionLambda((warn + Router.AvoidAtPercent) / 2, 1, false, Router);
        var atAvoid = ShadowPriceCalculator.SubscriptionLambda(Router.AvoidAtPercent, 1, false, Router);
        Assert.Equal(M.BaseShadowPrice, atWarn, 6);
        Assert.Equal(M.BaseShadowPrice * Math.Exp(M.ShadowSteepness / 2), mid, 6);
        Assert.Equal(M.BaseShadowPrice * Math.Exp(M.ShadowSteepness), atAvoid, 6);
        Assert.True(atWarn < mid && mid < atAvoid);
    }

    [Fact]
    public void Critical_reserve_soft_blocks_unprotected_actions()
    {
        var below = ShadowPriceCalculator.ForSubscription("claude", M.CriticalReservePercent - 1, 80, 0.9, false, null, Router);
        var at = ShadowPriceCalculator.ForSubscription("claude", M.CriticalReservePercent, 80, 0.9, false, null, Router);
        Assert.False(below.SoftBlockedForUnprotected);
        Assert.True(at.SoftBlockedForUnprotected);
    }

    [Fact]
    public void Money_without_budget_uses_the_configured_lambda()
    {
        var s = ShadowPriceCalculator.ForMoney("dsh", 50m, 5m, null, 1.5, Router);
        Assert.Equal(1.5, s.ShadowPrice, 6);
        Assert.Equal(WorkerBilling.Money, s.Billing);
        Assert.False(s.SoftBlockedForUnprotected);
    }

    [Fact]
    public void Money_with_budget_scales_by_one_plus_ratio_squared()
    {
        var s = ShadowPriceCalculator.ForMoney("dsh", 8m, 2m, 20m, 1.5, Router); // r = 0.5
        Assert.Equal(1.5 * 1.25, s.ShadowPrice, 6);
        Assert.Equal(50, s.EffectiveUsedPercent, 6);
    }

    [Fact]
    public void Unknown_uses_the_base_price()
    {
        var s = ShadowPriceCalculator.Unknown("x", WorkerBilling.Subscription, Router);
        Assert.Equal(M.BaseShadowPrice, s.ShadowPrice, 6);
        Assert.Equal(WorkerBilling.Subscription, s.Billing);
    }

    [Theory]
    [InlineData("low", 1.0)]
    [InlineData("medium", 1.5)]
    [InlineData("high", 2.4)]
    [InlineData("xhigh", 3.5)]
    [InlineData("MAX", 3.5)]
    [InlineData("none", 0.8)]
    [InlineData(null, 1.15)]
    public void Effort_multiplier(string? effort, double expected) =>
        Assert.Equal(expected, ShadowPriceCalculator.EffortMultiplier(effort, M), 6);

    [Fact]
    public void Softmax_sums_to_one_and_orders_by_score()
    {
        var p = ShadowPriceCalculator.Softmax([0.2, 0.5, 0.4]);
        Assert.Equal(1.0, p.Sum(), 9);
        Assert.True(p[1] > p[2] && p[2] > p[0]);
        Assert.Empty(ShadowPriceCalculator.Softmax([]));
    }
}
