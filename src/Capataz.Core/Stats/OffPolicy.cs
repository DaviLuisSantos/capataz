namespace Capataz.Core.Stats;

public sealed record ArmSummary(string Arm, int N, double Rate, double WilsonLow, double WilsonHigh, double MeanCostUsd);

public sealed record PolicyEstimate(string Policy, double Snips, double DoublyRobust, double Ess);

public sealed record OffPolicyReport(int Logged, IReadOnlyList<ArmSummary> Arms, IReadOnlyList<PolicyEstimate> Estimates);

/// <summary>One decision the logging policy really took: the arm, the probability it had and what came out of it.</summary>
public sealed record LoggedDecision(string Arm, double Propensity, double Reward, IReadOnlyList<string> EligibleArms);

/// <summary>
/// Off-policy estimators over a log of decisions. A policy is π(arm | decision): the probability it would give the arm
/// in the context of that decision.
/// </summary>
public static class OffPolicy
{
    /// <summary>Cap on the importance weight.</summary>
    public const double MaxWeight = 20;

    /// <summary>Below this effective sample size an estimate is not to be trusted.</summary>
    public const double MinEss = 30;

    /// <summary>Self-normalized IPS: Σ w·r / Σ w; 0 when the policy never matches the log.</summary>
    public static double Snips(IReadOnlyList<LoggedDecision> log, Func<LoggedDecision, string, double> policy)
    {
        double weights = 0, rewards = 0;
        foreach (var d in log)
        {
            var w = Weight(d, policy);
            weights += w;
            rewards += w * d.Reward;
        }

        return weights > 0 ? rewards / weights : 0;
    }

    /// <summary>Mean of Σa π(a)·r̂(a) + w·(r − r̂(chosen)); 0 for an empty log.</summary>
    public static double DoublyRobust(IReadOnlyList<LoggedDecision> log, Func<LoggedDecision, string, double> policy,
        Func<LoggedDecision, string, double> rewardModel)
    {
        double total = 0;
        foreach (var d in log)
        {
            foreach (var arm in d.EligibleArms)
            {
                var p = policy(d, arm);
                if (p > 0)
                    total += p * rewardModel(d, arm);
            }

            var w = Weight(d, policy);
            if (w > 0)
                total += w * (d.Reward - rewardModel(d, d.Arm));
        }

        return log.Count > 0 ? total / log.Count : 0;
    }

    /// <summary>Effective sample size: (Σ w)² / Σ w².</summary>
    public static double Ess(IReadOnlyList<LoggedDecision> log, Func<LoggedDecision, string, double> policy)
    {
        double sum = 0, squares = 0;
        foreach (var d in log)
        {
            var w = Weight(d, policy);
            sum += w;
            squares += w * w;
        }

        return squares > 0 ? sum * sum / squares : 0;
    }

    private static double Weight(LoggedDecision d, Func<LoggedDecision, string, double> policy)
    {
        var target = policy(d, d.Arm);
        if (target <= 0)
            return 0;
        return d.Propensity > 0 ? Math.Min(MaxWeight, target / d.Propensity) : MaxWeight;
    }
}
