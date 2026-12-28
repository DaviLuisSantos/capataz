using Capataz.Core.Budget;

namespace Capataz.Tests;

public class FreeCallOptionsTests
{
    [Fact]
    public void Defaults_match_the_free_call_policy()
    {
        var options = new FreeCallOptions();

        Assert.False(options.Enabled);
        Assert.Equal(80, options.ReservePercent);
        Assert.Equal(3, options.UnknownLimit);
        options.Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(100)]
    public void Accepts_reserve_percent_within_range(int percent)
    {
        var options = new FreeCallOptions { Enabled = true, ReservePercent = percent, UnknownLimit = 0 };

        options.Validate();

        Assert.True(options.Enabled);
        Assert.Equal(percent, options.ReservePercent);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void Rejects_reserve_percent_outside_range(int percent)
    {
        var options = new FreeCallOptions { ReservePercent = percent };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        Assert.Equal("ReservePercent", ex.ParamName);
    }

    [Fact]
    public void Rejects_negative_unknown_limit()
    {
        var options = new FreeCallOptions { UnknownLimit = -1 };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        Assert.Equal("UnknownLimit", ex.ParamName);
    }
}
