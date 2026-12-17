using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class DuelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static DuelResult Win(string winner, string loser) => new(winner, loser, "change", Now);

    private static WorkerEntry Worker(string name, string? quota = "q", int rank = 10, WorkerBilling billing = WorkerBilling.Subscription,
        bool direct = false) =>
        new(name, name, billing, Shell: false, Network: false, Models: [], Efforts: [],
            CostRank: rank, QuotaSource: quota, NeedsPlan: false, Direct: direct, CheapRepair: false, AnswersInPlace: false);

    private static QuotaSignal Idle(string worker) => new(worker, 5, "5h", null, Paced: 0, UnderPace: true);
    private static QuotaSignal Busy(string worker) => new(worker, 90, "5h", null, Paced: 90, UnderPace: false);

    private static DuelOptions On(double rate = 1) => new() { Enabled = true, Rate = rate };

    [Fact]
    public void The_fit_recovers_the_ordering_of_synthetic_comparisons()
    {
        // True strengths a:4, b:2, c:1, d:0.5, drawn from the model with a fixed seed.
        var strength = new Dictionary<string, double> { ["a"] = 4, ["b"] = 2, ["c"] = 1, ["d"] = 0.5 };
        var rng = new Random(42);
        var results = new List<DuelResult>();
        var names = strength.Keys.ToList();
        for (var i = 0; i < 2000; i++)
        {
            var x = names[rng.Next(names.Count)];
            var y = names[rng.Next(names.Count)];
            if (x == y) continue;
            results.Add(rng.NextDouble() < strength[x] / (strength[x] + strength[y]) ? Win(x, y) : Win(y, x));
        }

        var scores = BradleyTerry.Fit(results);

        Assert.Equal(["a", "b", "c", "d"], scores.Select(s => s.Worker));
        var byName = scores.ToDictionary(s => s.Worker, s => s.Score);
        Assert.Equal(1, Math.Exp(byName.Values.Average(Math.Log)), 6);
        // Ratios of the true strengths, within sampling noise (and the small prior).
        Assert.InRange(byName["a"] / byName["b"], 1.6, 2.5);
        Assert.InRange(byName["b"] / byName["d"], 3, 5.5);
    }

    [Fact]
    public void A_worker_that_never_won_stays_finite_and_last()
    {
        var results = Enumerable.Range(0, 5).Select(_ => Win("a", "b")).Append(Win("a", "c")).Append(Win("c", "b")).ToList();

        var scores = BradleyTerry.Fit(results);

        Assert.All(scores, s => Assert.True(double.IsFinite(s.Score) && s.Score > 0));
        Assert.Equal("b", scores[^1].Worker);
        Assert.Equal("a", scores[0].Worker);
    }

    [Fact]
    public void Without_duels_there_are_no_scores_and_no_prior()
    {
        Assert.Empty(BradleyTerry.Fit([]));
        Assert.Equal((0, 0), DuelReport.Empty.PriorFor("a", 1, 4));
    }

    [Fact]
    public void The_prior_needs_enough_duels_and_follows_the_score()
    {
        var results = Enumerable.Range(0, 30).Select(_ => Win("a", "b")).ToList();
        var report = DuelReport.Build(results, 1);

        Assert.Equal((0, 0), report.PriorFor("a", minDuels: 31, strength: 4));
        Assert.Equal((0, 0), report.PriorFor("a", minDuels: 20, strength: 0));
        Assert.Equal((0, 0), report.PriorFor("unknown", minDuels: 20, strength: 4));
        var (sa, fa) = report.PriorFor("a", 20, 4);
        var (sb, fb) = report.PriorFor("b", 20, 4);
        Assert.Equal(4, sa + fa, 9);
        Assert.True(sa > fa);
        Assert.True(sb < fb);
    }

    [Fact]
    public void A_job_becomes_a_duel_only_with_the_option_on_and_an_idle_quota_of_another_family()
    {
        var chosen = Worker("dsh", quota: null, billing: WorkerBilling.Money);
        var rival = Worker("codex");
        IReadOnlyList<WorkerEntry> eligible = [chosen, rival];

        var pair = DuelPlanner.Pick(On(), eligible, chosen, [Idle("codex")], 0.0);
        Assert.NotNull(pair);
        Assert.Equal(["dsh", "codex"], pair.Select(w => w.Name));

        // Off by default.
        Assert.Null(DuelPlanner.Pick(new DuelOptions(), eligible, chosen, [Idle("codex")], 0.0));
        Assert.False(new DuelOptions().Enabled);
        // No idle quota (over pace, or no reading).
        Assert.Null(DuelPlanner.Pick(On(), eligible, chosen, [Busy("codex")], 0.0));
        Assert.Null(DuelPlanner.Pick(On(), eligible, chosen, [], 0.0));
        // The draw is above the rate.
        Assert.Null(DuelPlanner.Pick(On(0.1), eligible, chosen, [Idle("codex")], 0.5));
        Assert.NotNull(DuelPlanner.Pick(On(0.1), eligible, chosen, [Idle("codex")], 0.05));
    }

    [Fact]
    public void A_duel_needs_a_different_family_and_a_subscription()
    {
        var chosen = Worker("codex");
        // Same family (by name) would be picked out by ModelFamilies; a pay-per-use rival has no quota to be idle.
        var paid = Worker("dsh", quota: null, billing: WorkerBilling.Money);

        Assert.Null(DuelPlanner.Pick(On(), [chosen, paid], chosen, [Idle("codex")], 0.0));
        Assert.Null(DuelPlanner.Pick(On(), [chosen], chosen, [Idle("codex")], 0.0));
    }

    [Fact]
    public void A_finished_duel_records_winner_and_loser_but_not_a_worker_that_never_ran()
    {
        static RaceFinished Race(string? winner, string loserStatus) => new(
            winner, "ranked_by_size_and_cost",
            [new RaceEntry("race-1", "dsh", "b1", RaceStatuses.Passed, null),
             new RaceEntry("race-2", "codex", "b2", loserStatus, null)],
            [], "size");

        var recorded = DuelPlanner.Result(Race("race-2", RaceStatuses.Passed));
        Assert.Equal(new DuelRecorded("codex", "dsh", "change", "ranked_by_size_and_cost", "size"), recorded);

        Assert.NotNull(DuelPlanner.Result(Race("race-1", RaceStatuses.FailedTests)));
        Assert.Null(DuelPlanner.Result(Race("race-1", RaceStatuses.NotRun)));
        Assert.Null(DuelPlanner.Result(Race("race-1", RaceStatuses.NoChanges)));
        Assert.Null(DuelPlanner.Result(Race(null, RaceStatuses.Passed)));
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NoRuns : IArmStatsSource
    {
        public Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ArmObservation>>([]);
    }

    private sealed class Duels(IReadOnlyList<DuelResult> results) : IDuelSource
    {
        public Task<IReadOnlyList<DuelResult>> ResultsAsync(CancellationToken ct) => Task.FromResult(results);
    }

    private static async Task<IReadOnlyDictionary<string, double>> Propensities(CapatazOptions o, IDuelSource? duels)
    {
        var trace = await Build.BanditAdvisor(new NoRuns(), Options.Create(o), new FixedTime(), null, duels).SuggestAsync(
            [Worker("a"), Worker("b")], RouteSignals.Empty, "r", "change", 10, false, new Random(3), CancellationToken.None);
        return trace!.Propensities;
    }

    [Fact]
    public async Task The_scores_lean_the_bandit_only_when_enabled_with_enough_duels()
    {
        var duels = new Duels([.. Enumerable.Range(0, 40).Select(_ => Win("a", "b"))]);

        var off = await Propensities(new CapatazOptions(), duels);
        Assert.Equal(off["a"], off["b"], 0.08);

        var enabled = new CapatazOptions { Duel = { Enabled = true, MinDuels = 20, PriorStrength = 40 } };
        var on = await Propensities(enabled, duels);
        Assert.True(on["a"] > on["b"] + 0.3);

        // Not enough duels: as if off.
        var few = await Propensities(new CapatazOptions { Duel = { Enabled = true, MinDuels = 100, PriorStrength = 40 } }, duels);
        Assert.Equal(off["a"], few["a"], 9);
    }
}
