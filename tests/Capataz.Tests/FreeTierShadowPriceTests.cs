using Capataz.Core;
using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class FreeTierShadowPriceTests
{
    private static readonly RouterOptions Router = new();
    private static MultidimensionalRoutingOptions M => Router.Multidimensional;

    [Fact]
    public void ForFreeTier_is_zero_below_75_percent_and_ramps_smoothly_up_to_100()
    {
        Assert.Equal(0, ShadowPriceCalculator.ForFreeTier("openrouter", 0, false, null, Router).ShadowPrice, 6);
        Assert.Equal(0, ShadowPriceCalculator.ForFreeTier("openrouter", 74.9, false, null, Router).ShadowPrice, 6);
        Assert.Equal(0, ShadowPriceCalculator.ForFreeTier("openrouter", 75, false, null, Router).ShadowPrice, 6);
        // t = 0.5 at 87.5 -> base * 0.25
        Assert.Equal(M.BaseShadowPrice * 0.25, ShadowPriceCalculator.ForFreeTier("openrouter", 87.5, false, null, Router).ShadowPrice, 6);
        Assert.Equal(M.BaseShadowPrice * Math.Exp(M.ShadowSteepness), ShadowPriceCalculator.ForFreeTier("openrouter", 100, false, null, Router).ShadowPrice, 6);
        Assert.Equal(WorkerBilling.Free, ShadowPriceCalculator.ForFreeTier("openrouter", 10, false, null, Router).Billing);
        // Monotonic ramp.
        var prev = -1.0;
        for (var p = 75.0; p <= 99.9; p += 1)
        {
            var lambda = ShadowPriceCalculator.ForFreeTier("openrouter", p, false, null, Router).ShadowPrice;
            Assert.True(lambda >= prev, $"lambda dropped at {p}%");
            prev = lambda;
        }
    }

    [Fact]
    public void ForFreeTier_soft_blocks_when_exhausted_or_at_100_percent()
    {
        Assert.True(ShadowPriceCalculator.ForFreeTier("gemini", 10, exhausted: true, null, Router).SoftBlockedForUnprotected);
        Assert.True(ShadowPriceCalculator.ForFreeTier("gemini", 100, false, null, Router).SoftBlockedForUnprotected);
        Assert.False(ShadowPriceCalculator.ForFreeTier("gemini", 99.9, false, null, Router).SoftBlockedForUnprotected);
        Assert.False(ShadowPriceCalculator.ForFreeTier("gemini", 50, false, null, Router).SoftBlockedForUnprotected);
        var exhausted = ShadowPriceCalculator.ForFreeTier("gemini", 10, true, null, Router);
        Assert.Equal(M.BaseShadowPrice * Math.Exp(M.ShadowSteepness), exhausted.ShadowPrice, 6);
    }

    [Fact]
    public void WorkerDefaults_Resolve_marks_gemini_and_opencode_as_Free_when_FreeTierOnly_is_enabled()
    {
        var options = new CapatazOptions();
        options.Gemini.FreeTierOnly = true;

        var gemini = WorkerDefaults.Resolve("gemini", options);
        Assert.Equal(WorkerBilling.Free, gemini.Billing);
        Assert.Equal(5, gemini.CostRank);
        Assert.Equal("gemini", gemini.QuotaSource);
        Assert.Contains("gemini-4-hydrogen", gemini.Models);
        Assert.Contains("gemini-3.5-flash-lite", gemini.Models);
        Assert.DoesNotContain(gemini.Models, m => m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase));

        // Default OpenCode models are all :free / openrouter/free -> Free.
        var opencode = WorkerDefaults.Resolve("opencode", options);
        Assert.Equal(WorkerBilling.Free, opencode.Billing);
        Assert.Equal(5, opencode.CostRank);
        Assert.Equal("openrouter", opencode.QuotaSource);

        // Without the guardrail, gemini stays Money.
        var moneyOptions = new CapatazOptions();
        Assert.Equal(WorkerBilling.Money, WorkerDefaults.Resolve("gemini", moneyOptions).Billing);
    }
}
