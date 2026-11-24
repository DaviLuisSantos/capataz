using Capataz.Core;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class PriceCalculatorTests
{
    private static readonly ModelPrice Price = new();

    // 2026-11-23 is a Monday.
    [Fact]
    public void Off_peak_cost_is_the_plain_sum()
    {
        var at = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        var cost = PriceCalculator.Cost(Price, 1_000_000, 1_000_000, 1_000_000, at);
        Assert.Equal(0.003m + 0.15m + 0.60m, cost);
    }

    [Theory]
    [InlineData(2026, 11, 23, 1, 0, true)]
    [InlineData(2026, 11, 23, 3, 59, true)]
    [InlineData(2026, 11, 23, 4, 0, false)]
    [InlineData(2026, 11, 23, 8, 0, true)]
    [InlineData(2026, 11, 23, 10, 0, false)]
    public void Peak_windows_double_the_cost(int y, int mo, int d, int h, int mi, bool peak)
    {
        var at = new DateTimeOffset(y, mo, d, h, mi, 0, TimeSpan.Zero);
        var cost = PriceCalculator.Cost(Price, 0, 1_000_000, 0, at);
        Assert.Equal(peak ? 0.30m : 0.15m, cost);
    }

    [Fact]
    public void Saturday_inside_the_window_is_not_peak()
    {
        var at = new DateTimeOffset(2026, 11, 28, 2, 0, 0, TimeSpan.Zero); // Saturday
        Assert.Equal(DayOfWeek.Saturday, at.DayOfWeek);
        Assert.Equal(0.15m, PriceCalculator.Cost(Price, 0, 1_000_000, 0, at));
    }

    [Fact]
    public void Peak_is_evaluated_in_utc()
    {
        var at = new DateTimeOffset(2026, 11, 23, 0, 30, 0, TimeSpan.FromHours(-3)); // 03:30 UTC Monday
        Assert.Equal(0.30m, PriceCalculator.Cost(Price, 0, 1_000_000, 0, at));
    }
}
