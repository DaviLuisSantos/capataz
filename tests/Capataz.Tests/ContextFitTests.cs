using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class ContextFitTests
{
    private static readonly ContextRoutingOptions Opts = new() { SafetyFactor = 1.0, ReserveTokens = 1000 };

    private static WorkerEntry Entry(string name, int? window, int cost = 10) =>
        new(name, "", WorkerBilling.Money, false, false, [], [], cost, null, false, false, false, false, MaxContextTokens: window);

    [Fact]
    public void RequiredAppliesFactorAndReserve()
    {
        var o = new ContextRoutingOptions { SafetyFactor = 1.25, ReserveTokens = 24000 };

        Assert.Equal(125 + 24000, ContextFit.Required(100, o));
    }

    [Fact]
    public void NullWindowOrNullTokensAlwaysFit()
    {
        Assert.True(ContextFit.Fits(Entry("a", null), 10_000_000, Opts));
        Assert.True(ContextFit.Fits(Entry("a", 10), null, Opts));
    }

    [Fact]
    public void DisabledIgnoresTheWindow()
    {
        var o = new ContextRoutingOptions { Enabled = false };

        Assert.True(ContextFit.Fits(Entry("a", 10), 10_000_000, o));
        var (fit, excluded) = ContextFit.Filter([Entry("a", 10)], 10_000_000, o);
        Assert.Single(fit);
        Assert.Empty(excluded);
    }

    [Fact]
    public void FilterExcludesWhatDoesNotFit()
    {
        var (fit, excluded) = ContextFit.Filter([Entry("small", 5000), Entry("big", 100_000)], 10_000, Opts);

        Assert.Equal(["big"], fit.Select(e => e.Name));
        Assert.Equal([new WorkerExclusion("small", WorkerExclusions.ContextTooSmall)], excluded);
    }

    [Fact]
    public void WhenNoneFitsTheLargestWindowStays()
    {
        var (fit, excluded) = ContextFit.Filter([Entry("a", 2000), Entry("b", 4000), Entry("c", 3000)], 1_000_000, Opts);

        Assert.Equal(["b"], fit.Select(e => e.Name));
        Assert.Equal(2, excluded.Count);
    }

    [Fact]
    public void FilterNeverReturnsEmptyForNonEmptyInput()
    {
        var (fit, _) = ContextFit.Filter([Entry("a", 1)], 1_000_000, Opts);

        Assert.Single(fit);
    }

    [Fact]
    public void EmptyInputStaysEmpty()
    {
        var (fit, excluded) = ContextFit.Filter([], 100, Opts);

        Assert.Empty(fit);
        Assert.Empty(excluded);
    }
}
