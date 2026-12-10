using Capataz.Core.Jobs;

namespace Capataz.Core.Stats;

/// <summary>
/// One decision the bandit applied, with what it saw: the prompt and context, the arms it could pick, the arm it drew,
/// the probability it had and the outcome (1 = the job completed).
/// </summary>
public sealed record ReplayDecision(DateTimeOffset At, string Prompt, string TaskKind, string RepoKey,
    IReadOnlyList<string> EligibleArms, string Arm, double Propensity, double Reward);

/// <summary>
/// The bandit with and without the kNN prior, replayed over the history.
/// <para>
/// Off-policy (SNIPS, DR and ESS, the estimators of the off-policy block): over the <see cref="Logged"/> decisions the
/// bandit applied, each policy is rebuilt as it would have been at that moment (only earlier runs, same decay and
/// weights, no quota pressure and no duel prior) and its propensities are weighed against the recorded ones. Null
/// without any such decision.
/// </para>
/// <para>
/// Predictive: over the <see cref="Replayed"/> labelled runs of the period, in time order, the posterior mean of the
/// arm that ran (from the earlier runs only) is scored against its outcome, with and without the prior: Brier score and
/// log-loss, lower is better. <see cref="WithNeighbours"/> runs got any pseudo-count; the "Touched" scores are over them
/// only (elsewhere both policies agree).
/// </para>
/// <see cref="BelowGate"/>: fewer than <see cref="Gate"/> labelled runs (the volume issue #23 waits for before turning it on).
/// </summary>
public sealed record KnnPriorReport(int LabelledRuns, int Gate, bool BelowGate, KnnSettings Settings,
    int Logged, PolicyEstimate? Without, PolicyEstimate? With,
    int Replayed, int WithNeighbours, double BrierWithout, double BrierWith, double LogLossWithout, double LogLossWith,
    double BrierTouchedWithout, double BrierTouchedWith);

public static class KnnPriorEvaluation
{
    /// <summary>Labelled runs the literature needs before a kNN prior pays off (issue #23).</summary>
    public const int Gate = 200;

    /// <summary>
    /// <paramref name="history"/>: every labelled run that may serve as evidence (at least <c>HistoryDays</c> before
    /// <paramref name="from"/>); the predictive replay scores those in [<paramref name="from"/>, <paramref name="to"/>).
    /// <paramref name="subscription"/> says whether a worker costs nothing per call. Deterministic for a given
    /// <paramref name="seed"/>: both policies draw from the same random sequence.
    /// </summary>
    public static KnnPriorReport Evaluate(IReadOnlyList<ArmObservation> history, IReadOnlyList<ReplayDecision> logged,
        DateTimeOffset from, DateTimeOffset to, BanditOptions bandit, double halfLifeDays, int historyDays,
        Func<string, bool> subscription, ITaskEmbedder embedder, int seed = 23)
    {
        var settings = bandit.KnnSettings();
        var ordered = history.OrderBy(o => o.At).ToList();
        var index = KnnPriorIndex.Build(ordered, embedder, logged.Select(d => d.Prompt));
        var window = TimeSpan.FromDays(Math.Max(0, historyDays));

        ScopedArmStats StatsAt(DateTimeOffset at) =>
            ScopedArmStats.Build(ordered.Where(o => o.At < at && (historyDays <= 0 || o.At >= at - window)), at, halfLifeDays);

        // Predictive replay.
        var targets = ordered.Where(o => o.At >= from && o.At < to && !string.IsNullOrWhiteSpace(o.Prompt)).ToList();
        double brier0 = 0, brier1 = 0, loss0 = 0, loss1 = 0, touched0 = 0, touched1 = 0;
        var touched = 0;
        foreach (var run in targets)
        {
            var stats = StatsAt(run.At);
            var arm = run.ArmId.ToLowerInvariant();
            var prior = index.PseudoCounts(run.Prompt!, run.TaskKind, run.RepoKey, [arm], settings, run.At)[arm];
            var p0 = HierarchicalBanditSelector.Posterior(arm, stats.Get, run.RepoKey, run.TaskKind, bandit.PriorKappa).Mean;
            var p1 = HierarchicalBanditSelector.Posterior(arm, stats.Get, run.RepoKey, run.TaskKind, bandit.PriorKappa, prior).Mean;
            var y = run.Success ? 1.0 : 0.0;
            brier0 += (p0 - y) * (p0 - y);
            brier1 += (p1 - y) * (p1 - y);
            loss0 += LogLoss(p0, y);
            loss1 += LogLoss(p1, y);
            if (prior.S + prior.F > 0)
            {
                touched++;
                touched0 += (p0 - y) * (p0 - y);
                touched1 += (p1 - y) * (p1 - y);
            }
        }

        // Off-policy replay.
        PolicyEstimate? without = null, with = null;
        if (logged.Count > 0)
        {
            var log = new List<LoggedDecision>(logged.Count);
            var piWithout = new Dictionary<LoggedDecision, IReadOnlyDictionary<string, double>>(ReferenceEqualityComparer.Instance);
            var piWith = new Dictionary<LoggedDecision, IReadOnlyDictionary<string, double>>(ReferenceEqualityComparer.Instance);
            var means = new Dictionary<LoggedDecision, IReadOnlyDictionary<string, double>>(ReferenceEqualityComparer.Instance);
            var selector = new HierarchicalBanditSelector(bandit.PriorKappa, bandit.LambdaPerUsd, bandit.MuPerSec,
                bandit.QuotaPenalty, bandit.ExploreFloor, bandit.Samples);
            var i = 0;
            foreach (var d in logged.OrderBy(d => d.At))
            {
                var arms = d.EligibleArms.Select(a => a.ToLowerInvariant()).Append(d.Arm.ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal).ToList();
                var stats = StatsAt(d.At);
                var candidates = arms.Select(a =>
                {
                    var (worker, model) = ArmIds.Parse(a);
                    return new ArmCandidate(a, worker, model, subscription(worker) ? 0 : stats.MeanCostUsd(a),
                        stats.MeanDurationSec(a), 0);
                }).ToList();
                var prior = index.PseudoCounts(d.Prompt, d.TaskKind, d.RepoKey, arms, settings, d.At);
                var decision = new LoggedDecision(d.Arm.ToLowerInvariant(), d.Propensity, d.Reward, arms);
                log.Add(decision);
                piWithout[decision] = selector.Select(candidates, stats.Get, d.RepoKey, d.TaskKind, new Random(seed + i)).Propensities;
                piWith[decision] = selector.Select(candidates, stats.Get, d.RepoKey, d.TaskKind, new Random(seed + i), prior).Propensities;
                means[decision] = arms.ToDictionary(a => a,
                    a => HierarchicalBanditSelector.Posterior(a, stats.Get, d.RepoKey, d.TaskKind, bandit.PriorKappa).Mean,
                    StringComparer.Ordinal);
                i++;
            }

            double RewardModel(LoggedDecision d, string arm) => means[d].GetValueOrDefault(arm, 0.5);
            PolicyEstimate Estimate(string name, Dictionary<LoggedDecision, IReadOnlyDictionary<string, double>> pi)
            {
                double Policy(LoggedDecision d, string arm) => pi[d].GetValueOrDefault(arm);
                return new PolicyEstimate(name, OffPolicy.Snips(log, Policy), OffPolicy.DoublyRobust(log, Policy, RewardModel),
                    OffPolicy.Ess(log, Policy));
            }

            without = Estimate("bandit sem kNN", piWithout);
            with = Estimate("bandit com kNN", piWith);
        }

        var labelled = ordered.Count(o => !string.IsNullOrWhiteSpace(o.Prompt));
        var n = Math.Max(1, targets.Count);
        var t = Math.Max(1, touched);
        return new KnnPriorReport(labelled, Gate, labelled < Gate, settings, logged.Count, without, with,
            targets.Count, touched, brier0 / n, brier1 / n, loss0 / n, loss1 / n, touched0 / t, touched1 / t);
    }

    private static double LogLoss(double p, double y)
    {
        var clamped = Math.Clamp(p, 1e-6, 1 - 1e-6);
        return -(y * Math.Log(clamped) + (1 - y) * Math.Log(1 - clamped));
    }
}
