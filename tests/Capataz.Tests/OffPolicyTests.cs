using Capataz.Core.Stats;

namespace Capataz.Tests;

public class OffPolicyTests
{
    private static LoggedDecision Decision(string arm, double propensity, double reward) =>
        new(arm, propensity, reward, ["a", "b"]);

    private static Func<LoggedDecision, string, double> Always(string arm) => (_, a) => a == arm ? 1 : 0;

    [Fact]
    public void The_logging_policy_gets_the_observed_mean()
    {
        // 75% a, 25% b, logged with those propensities.
        var log = Enumerable.Range(0, 100)
            .Select(i => i % 4 == 0 ? Decision("b", 0.25, i % 8 == 0 ? 1 : 0) : Decision("a", 0.75, i % 3 == 0 ? 0 : 1))
            .ToList();
        Func<LoggedDecision, string, double> logging = (_, a) => a == "a" ? 0.75 : 0.25;

        var mean = log.Average(d => d.Reward);

        Assert.Equal(mean, OffPolicy.Snips(log, logging), 9);
        Assert.Equal(100, OffPolicy.Ess(log, logging), 9);
        // With a constant reward model the correction brings DR back to the observed mean.
        Assert.Equal(mean, OffPolicy.DoublyRobust(log, logging, (_, _) => 0.3), 9);
    }

    [Fact]
    public void Manual_case()
    {
        // Weights for "always a": 2, 4 and 0.
        List<LoggedDecision> log = [Decision("a", 0.5, 1), Decision("a", 0.25, 0), Decision("b", 0.5, 1)];

        Assert.Equal(1.0 / 3, OffPolicy.Snips(log, Always("a")), 9);
        Assert.Equal(36.0 / 20, OffPolicy.Ess(log, Always("a")), 9);
        // (0.5 + 2·0.5) + (0.5 + 4·(-0.5)) + 0.5 = 0.5, over 3.
        Assert.Equal(0.5 / 3, OffPolicy.DoublyRobust(log, Always("a"), (_, _) => 0.5), 9);
    }

    [Fact]
    public void Weights_are_clipped_at_twenty()
    {
        List<LoggedDecision> log = [Decision("a", 0.001, 1), Decision("a", 1, 0)];

        Assert.Equal(20.0 / 21, OffPolicy.Snips(log, Always("a")), 9);
    }

    [Fact]
    public void A_policy_that_never_matches_has_no_sample()
    {
        List<LoggedDecision> log = [Decision("a", 0.5, 1)];

        Assert.Equal(0, OffPolicy.Snips(log, Always("b")));
        Assert.Equal(0, OffPolicy.Ess(log, Always("b")));
        Assert.Equal(0.7, OffPolicy.DoublyRobust(log, Always("b"), (_, _) => 0.7), 9);
        Assert.Equal(0, OffPolicy.DoublyRobust([], Always("a"), (_, _) => 0.7));
    }
}
