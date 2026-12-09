using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class TokenEstimatorTests
{
    [Fact]
    public void NullAndEmptyAreZero()
    {
        Assert.Equal(0, TokenEstimator.Estimate(null, 3.5));
        Assert.Equal(0, TokenEstimator.Estimate("", 3.5));
    }

    [Fact]
    public void EstimateRoundsUp()
    {
        Assert.Equal(3, TokenEstimator.Estimate(new string('a', 10), 4));
        Assert.Equal(10, TokenEstimator.Estimate(new string('a', 10), 1));
    }

    [Fact]
    public void ForJobSumsEverythingPlusOverhead()
    {
        var o = new ContextRoutingOptions { CharsPerToken = 2, PromptOverheadChars = 100 };

        var tokens = TokenEstimator.ForJob(new string('a', 10), new string('b', 20), new string('c', 30), 40, o);

        Assert.Equal(100, tokens); // (10+20+30+40+100)/2
    }

    [Fact]
    public void ForJobAcceptsMissingParts()
    {
        var o = new ContextRoutingOptions { CharsPerToken = 4, PromptOverheadChars = 0 };

        Assert.Equal(3, TokenEstimator.ForJob(new string('a', 10), null, null, 0, o));
    }
}
