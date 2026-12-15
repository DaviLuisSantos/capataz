using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>One arm to choose from. QuotaPressure: 0..1 between WarnAtPercent and AvoidAtPercent.</summary>
public sealed record ArmCandidate(string ArmId, string Worker, string? Model, double EstimatedCostUsd,
    double EstimatedDurationSec, double QuotaPressure);

/// <summary>The sampled arm and the probability every arm had of being sampled.</summary>
public sealed record BanditSelection(ArmCandidate Chosen, IReadOnlyDictionary<string, double> Propensities,
    IReadOnlyDictionary<string, (double Mean, double WilsonLow, double EffN)> Diagnostics);

/// <summary>
/// Hierarchical Beta Thompson sampling (global, then kind, then repository and kind): each scope's posterior mean is the
/// prior of the next, with the strength of <c>priorKappa</c> observations. An optional contextual prior (the kNN
/// pseudo-counts of <see cref="KnnPriorIndex"/>) is added to the last scope's Beta. Utility is the sampled success rate
/// less cost, duration and quota pressure.
/// </summary>
public sealed class HierarchicalBanditSelector(
    double priorKappa = 6.0,
    double lambdaPerUsd = 1.5,
    double muPerSec = 0.0005,
    double quotaPenalty = 0.25,
    double exploreFloor = 0.05,
    int samples = 1000)
{
    private const double MinShape = 1e-6;

    /// <summary>
    /// The arm is drawn from the propensities (never their maximum), so the logged probability is the one used.
    /// <paramref name="arms"/> must have distinct ids; <paramref name="statsForScope"/> returns decayed counts.
    /// </summary>
    public BanditSelection Select(
        IReadOnlyList<ArmCandidate> arms,
        Func<string, string, (double S, double F)> statsForScope,
        string repoKey,
        string taskKind,
        Random rng,
        IReadOnlyDictionary<string, (double S, double F)>? contextPrior = null)
    {
        if (arms.Count == 0)
            throw new ArgumentException("No arm to choose from.", nameof(arms));

        var posteriors = new (double A, double B)[arms.Count];
        var penalties = new double[arms.Count];
        var diagnostics = new Dictionary<string, (double, double, double)>(arms.Count);

        for (var i = 0; i < arms.Count; i++)
        {
            var (a, b, mean, effective) = Posterior(arms[i].ArmId, statsForScope, repoKey, taskKind, priorKappa,
                contextPrior?.GetValueOrDefault(arms[i].ArmId) ?? default);
            posteriors[i] = (a, b);
            penalties[i] = lambdaPerUsd * arms[i].EstimatedCostUsd
                + muPerSec * arms[i].EstimatedDurationSec
                + quotaPenalty * arms[i].QuotaPressure;
            diagnostics[arms[i].ArmId] = (mean, ArmStatistics.Wilson(mean * effective, effective).Low, effective);
        }

        var draws = Math.Max(1, samples);
        var wins = new int[arms.Count];
        for (var draw = 0; draw < draws; draw++)
        {
            var best = 0;
            var bestScore = double.NegativeInfinity;
            for (var i = 0; i < arms.Count; i++)
            {
                var score = SampleBeta(posteriors[i].A, posteriors[i].B, rng) - penalties[i];
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }

            wins[best]++;
        }

        var floor = Math.Clamp(exploreFloor, 0, 1);
        var probabilities = new double[arms.Count];
        var propensities = new Dictionary<string, double>(arms.Count);
        for (var i = 0; i < arms.Count; i++)
        {
            probabilities[i] = (1 - floor) * (wins[i] / (double)draws) + floor / arms.Count;
            propensities[arms[i].ArmId] = probabilities[i];
        }

        return new BanditSelection(arms[SampleCategorical(probabilities, rng)], propensities, diagnostics);
    }

    /// <summary>
    /// The Beta of an arm through the scopes, plus <paramref name="contextPrior"/> in the last one. Effective: the
    /// arm's own (decayed) runs in the last scope.
    /// </summary>
    public static (double A, double B, double Mean, double Effective) Posterior(string armId,
        Func<string, string, (double S, double F)> statsForScope, string repoKey, string taskKind, double priorKappa,
        (double S, double F) contextPrior = default)
    {
        string[] scopes = ["global", $"kind:{taskKind}", $"repo:{repoKey}|kind:{taskKind}"];
        double mean = 0.5, kappa = 2.0, a = 1, b = 1, effective = 0;
        for (var i = 0; i < scopes.Length; i++)
        {
            var (s, f) = statsForScope(armId, scopes[i]);
            effective = s + f;
            if (i == scopes.Length - 1)
            {
                s += Math.Max(0, contextPrior.S);
                f += Math.Max(0, contextPrior.F);
            }

            a = Math.Max(MinShape, mean * kappa + s);
            b = Math.Max(MinShape, (1 - mean) * kappa + f);
            mean = a / (a + b);
            kappa = priorKappa;
        }

        return (a, b, mean, effective);
    }

    private static double SampleBeta(double a, double b, Random rng)
    {
        double x = SampleGamma(a, rng), y = SampleGamma(b, rng);
        var sum = x + y;
        // Tiny shapes can underflow both draws; the distribution is then all at 0 and 1.
        return sum > 0 ? x / sum : rng.NextDouble() < a / (a + b) ? 1 : 0;
    }

    /// <summary>Marsaglia and Tsang.</summary>
    private static double SampleGamma(double shape, Random rng)
    {
        if (shape < 1)
            return SampleGamma(shape + 1, rng) * Math.Pow(rng.NextDouble(), 1 / shape);

        double d = shape - 1.0 / 3.0, c = 1 / Math.Sqrt(9 * d);
        while (true)
        {
            var z = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
            var t = 1 + c * z;
            if (t <= 0)
                continue;
            var v = t * t * t;
            var u = rng.NextDouble();
            if (u < 1 - 0.0331 * z * z * z * z || Math.Log(u) < 0.5 * z * z + d * (1 - v + Math.Log(v)))
                return d * v;
        }
    }

    private static int SampleCategorical(double[] probabilities, Random rng)
    {
        double u = rng.NextDouble(), accumulated = 0;
        for (var i = 0; i < probabilities.Length - 1; i++)
        {
            accumulated += probabilities[i];
            if (u < accumulated)
                return i;
        }

        return probabilities.Length - 1;
    }
}

/// <summary>
/// Builds the arms of the eligible workers, with their past runs and quota, and asks the selector. The cost weight is
/// the paced one when <paramref name="pacer"/> paces it (<c>Router.Bandit.Pacing</c>).
/// </summary>
public sealed class BanditAdvisor(
    IArmStatsSource source, IOptions<CapatazOptions> options, TimeProvider time, Capataz.Core.Budget.ILambdaPacer? pacer = null,
    IDuelSource? duels = null, ITaskEmbedder? embedder = null)
{
    /// <summary>
    /// Null when no worker can be an arm. Workers with Direct are never one. With <c>Router:Bandit:KnnPrior</c> and a
    /// <paramref name="prompt"/>, the arms also get the kNN prior of the past runs most like it, and the trace's policy
    /// version ends in "+knn".
    /// </summary>
    public async Task<BanditTrace?> SuggestAsync(IReadOnlyList<WorkerEntry> eligible, RouteSignals signals, string repoKey,
        string taskKind, int promptChars, bool apply, Random rng, CancellationToken ct, string? prompt = null)
    {
        var arms = eligible
            .Where(w => !w.Direct)
            .SelectMany(w => w.Models.DefaultIfEmpty<string?>(null).Select(m => (Worker: w, Model: m)))
            .DistinctBy(a => ArmIds.Of(a.Worker.Name, a.Model))
            .ToList();
        if (arms.Count == 0)
            return null;

        var router = options.Value.Router;
        var now = time.GetUtcNow();
        var observations = await source.ObservationsAsync(now - TimeSpan.FromDays(router.HistoryDays), ct).ConfigureAwait(false);
        var stats = ScopedArmStats.Build(observations, now, router.HalfLifeDays);

        var candidates = arms.Select(a =>
        {
            var id = ArmIds.Of(a.Worker.Name, a.Model);
            return new ArmCandidate(id, a.Worker.Name, a.Model, CostOf(a.Worker, a.Model, stats.MeanCostUsd(id), now),
                stats.MeanDurationSec(id), QuotaPressure(a.Worker, signals.Quotas, router));
        }).ToList();

        var bandit = router.Bandit;
        var lambda = (pacer is null ? null : await pacer.PacedAsync(ct).ConfigureAwait(false)) ?? bandit.LambdaPerUsd;
        var selector = new HierarchicalBanditSelector(bandit.PriorKappa, lambda, bandit.MuPerSec,
            bandit.QuotaPenalty, bandit.ExploreFloor, bandit.Samples);
        var knn = KnnPrior(observations, candidates, prompt, repoKey, taskKind);
        var statsForScope = await WithDuelPriorAsync(stats, ct).ConfigureAwait(false);
        var selection = selector.Select(candidates, statsForScope, repoKey, taskKind, rng, knn);

        // Recorded for later analysis only; computed after the draw and without touching it.
        var efforts = arms.SelectMany(a => EffortsOf(a.Worker, ArmIds.Of(a.Worker.Name, a.Model))).ToList();

        var policy = knn is null ? bandit.PolicyVersion : bandit.PolicyVersion + KnnPolicySuffix;
        return new BanditTrace(policy, candidates.Select(c => c.ArmId).ToList(), selection.Propensities,
            selection.Chosen.ArmId, selection.Propensities[selection.Chosen.ArmId], apply, taskKind, repoKey, promptChars,
            efforts.Count > 0 ? efforts : null);

        // Only the efforts the worker has: one that ignores the setting may still have a run recorded with it.
        IEnumerable<EffortEstimate> EffortsOf(WorkerEntry worker, string armId)
        {
            foreach (var effort in worker.Efforts)
            {
                var (s, f) = stats.GetEffort(armId, effort, $"kind:{taskKind}");
                if (s + f <= 0)
                    continue;
                var arm = HierarchicalBanditSelector.Posterior(armId, statsForScope, repoKey, taskKind, bandit.PriorKappa,
                    knn?.GetValueOrDefault(armId) ?? default).Mean;
                var kappa = Math.Max(0, bandit.PriorKappa);
                yield return new EffortEstimate(armId, effort, s + f, s, (arm * kappa + s) / (kappa + s + f));
            }
        }
    }

    public const string KnnPolicySuffix = "+knn";

    /// <summary>Null when the option is off, without a prompt, or when the prior cannot be built (never stops the bandit).</summary>
    private IReadOnlyDictionary<string, (double S, double F)>? KnnPrior(IReadOnlyList<ArmObservation> observations,
        IReadOnlyList<ArmCandidate> candidates, string? prompt, string repoKey, string taskKind)
    {
        var bandit = options.Value.Router.Bandit;
        if (!bandit.KnnPrior || string.IsNullOrWhiteSpace(prompt))
            return null;
        try
        {
            var index = KnnPriorIndex.Build(observations, embedder ?? HashedTextEmbedder.Default, [prompt]);
            return index.PseudoCounts(prompt, taskKind, repoKey, candidates.Select(c => c.ArmId), bandit.KnnSettings());
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The statistics of the arms; with <c>Duel:Enabled</c> and enough duels, the "global" scope of each arm also holds
    /// the pseudo-counts of its worker's Bradley-Terry score (<see cref="DuelReport.PriorFor"/>), which the narrower scopes
    /// inherit as their prior. The real runs of the arm weigh more and more against it as they come.
    /// </summary>
    private async Task<Func<string, string, (double S, double F)>> WithDuelPriorAsync(ScopedArmStats stats, CancellationToken ct)
    {
        var duel = options.Value.Duel;
        if (!duel.Enabled || duels is null || duel.PriorStrength <= 0)
            return stats.Get;
        DuelReport report;
        try
        {
            report = DuelReport.Build(await duels.ResultsAsync(ct).ConfigureAwait(false), duel.Smoothing);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return stats.Get;
        }

        if (report.Duels < Math.Max(1, duel.MinDuels))
            return stats.Get;
        return (arm, scope) =>
        {
            var (s, f) = stats.Get(arm, scope);
            if (scope != "global")
                return (s, f);
            var (ps, pf) = report.PriorFor(ArmIds.Parse(arm).Worker, duel.MinDuels, duel.PriorStrength);
            return (s + ps, f + pf);
        };
    }

    /// <summary>
    /// A subscription worker costs nothing per call (its price is the quota pressure); a pay-per-use worker costs its
    /// mean, times the peak multiplier of its price when it runs inside a peak window.
    /// </summary>
    private const string DshName = "dsh";

    private double CostOf(WorkerEntry worker, string? model, double meanCostUsd, DateTimeOffset now)
    {
        if (worker.Billing == WorkerBilling.Subscription)
            return 0;
        var dsh = options.Value.Dsh;
        var price = model is not null && dsh.ModelPrices.TryGetValue(model, out var modelPrice) ? modelPrice : dsh.Price;
        // Only dsh has a peak window; the other paid workers (OpenRouter, OpenCode) are not repriced by it.
        return string.Equals(worker.Name, DshName, StringComparison.OrdinalIgnoreCase)
            ? meanCostUsd * (double)PriceCalculator.PeakMultiplier(price, now)
            : meanCostUsd;
    }

    /// <summary>0 up to WarnAtPercent, 1 from AvoidAtPercent on, linear between; 0 without a quota reading.</summary>
    private static double QuotaPressure(WorkerEntry worker, IReadOnlyList<QuotaSignal> quotas, RouterOptions router)
    {
        if (worker.QuotaSource is not { } quotaSource)
            return 0;
        if ((UsedBy(quotas, worker.Name) ?? UsedBy(quotas, quotaSource)) is not { } used)
            return 0;

        var range = router.AvoidAtPercent - router.EffectiveWarnAtPercent;
        return range > 0
            ? Math.Clamp((used - router.EffectiveWarnAtPercent) / range, 0, 1)
            : used >= router.AvoidAtPercent ? 1 : 0;
    }

    private static double? UsedBy(IReadOnlyList<QuotaSignal> quotas, string name) => quotas
        .Where(q => string.Equals(q.Worker, name, StringComparison.OrdinalIgnoreCase))
        .Max(q => (double?)q.PacedPercent);
}
