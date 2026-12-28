using Capataz.Core.Budget;
using Xunit;

namespace Capataz.Tests;

public class FreeSessionLimitTests
{
    [Fact]
    public void Ceiling_WhenRemainingIsNull_ReturnsUnknownLimit()
    {
        Assert.Equal(5, FreeSessionLimit.Ceiling(null, 20, 5));
        Assert.Equal(0, FreeSessionLimit.Ceiling(null, 0, 0));
    }

    [Theory]
    [InlineData(0, 20, 5, 0)]
    [InlineData(10, 0, 5, 10)]
    [InlineData(10, 100, 5, 0)]
    [InlineData(10, 25, 5, 7)]
    [InlineData(1, 50, 5, 0)]
    [InlineData(99, 10, 5, 89)]
    public void Ceiling_FloorsSpendableCount(int remaining, int reservePercent, int unknownLimit, int expected)
    {
        Assert.Equal(expected, FreeSessionLimit.Ceiling(remaining, reservePercent, unknownLimit));
    }

    [Fact]
    public void Ceiling_LargeRemaining_DoesNotOverflow()
    {
        int expected = (int)((long)int.MaxValue * 90 / 100);
        Assert.Equal(expected, FreeSessionLimit.Ceiling(int.MaxValue, 10, 5));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void Ceiling_InvalidReservePercent_ThrowsArgumentOutOfRangeException(int reservePercent)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeSessionLimit.Ceiling(10, reservePercent, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeSessionLimit.Ceiling(null, reservePercent, 5));
    }

    [Fact]
    public void Ceiling_NegativeUnknownLimit_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeSessionLimit.Ceiling(null, 20, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeSessionLimit.Ceiling(10, 20, -1));
    }

    [Fact]
    public void Ceiling_NegativeRemaining_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeSessionLimit.Ceiling(-1, 20, 5));
    }
}
