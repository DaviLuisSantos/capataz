using Capataz.Core.Stats;

namespace Capataz.Tests;

public class FreeCallComparisonTests
{
    [Fact]
    public void Savings_when_fewer_calls_per_approval()
    {
        var result = FreeCallComparison.SavingsPercent(100, 10, 50, 10);
        Assert.Equal(50d, result!.Value, 6);
    }

    [Fact]
    public void Growth_when_more_calls_per_approval()
    {
        var result = FreeCallComparison.SavingsPercent(50, 10, 100, 10);
        Assert.Equal(-100d, result!.Value, 6);
    }

    [Theory]
    [InlineData(0, 1, 10, 1)]
    [InlineData(10, 0, 10, 1)]
    [InlineData(10, 1, 10, 0)]
    [InlineData(10, 1, -1, 1)]
    public void Null_when_denominator_or_negative_calls(long priorCalls, int priorApproved, long currentCalls, int currentApproved)
    {
        Assert.Null(FreeCallComparison.SavingsPercent(priorCalls, priorApproved, currentCalls, currentApproved));
    }
}
