using Capataz.Tests.Support;
using System.Diagnostics;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Tests that measure elapsed time run alone: the rest of the suite competes for the processor.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "Timing";
}

[Collection(TimingCollection.Name)]
public sealed class BanditSelectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Source(params ArmObservation[] observations) : IArmStatsSource
    {
        public DateTimeOffset? Since { get; private set; }

        public Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct)
        {
            Since = since;
            return Task.FromResult<IReadOnlyList<ArmObservation>>(observations);
        }
    }

    private static WorkerEntry Worker(string name, string[]? models = null, bool direct = false, string? quotaSource = null) =>
        new(name, name, WorkerBilling.Subscription, Shell: false, Network: false, Models: models ?? [], Efforts: [],
            CostRank: 10, QuotaSource: quotaSource, NeedsPlan: false, Direct: direct, CheapRepair: false, AnswersInPlace: false);

    private static ArmCandidate Arm(string id) => new(id, id, null, 0, 0, 0);

    private static ArmObservation[] Runs(string worker, bool success, int count, string repo = "old") =>
        [.. Enumerable.Range(0, count).Select(_ =>
            new ArmObservation(worker, worker, null, "change", repo, success, null, 1000, Now.AddDays(-1)))];

    private static Task<BanditTrace?> Suggest(Source source, IReadOnlyList<WorkerEntry> eligible, RouteSignals? signals = null,
        string repo = "old", bool apply = false) =>
        Build.BanditAdvisor(source, Options.Create(new CapatazOptions()), new FixedTime())
            .SuggestAsync(eligible, signals ?? RouteSignals.Empty, repo, "change", 42, apply, new Random(7), CancellationToken.None);

    [Fact]
    public async Task Propensities_sum_to_one_and_keep_the_exploration_floor()
    {
        var source = new Source([.. Runs("a", true, 40), .. Runs("b", false, 40), .. Runs("c", false, 40)]);

        var trace = await Suggest(source, [Worker("a"), Worker("b"), Worker("c")]);

        Assert.NotNull(trace);
        Assert.Equal(1, trace.Propensities.Values.Sum(), 9);
        Assert.All(trace.Propensities.Values, p => Assert.True(p >= 0.05 / 3 - 1e-12));
        Assert.Equal(trace.Propensities[trace.SuggestedArm], trace.SuggestedPropensity);
    }

    [Fact]
    public async Task Efforts_are_recorded_without_changing_the_choice()
    {
        ArmObservation[] runs = [.. Runs("a", true, 10), .. Runs("a", false, 10), .. Runs("b", true, 10)];
        ArmObservation[] withEffort =
        [
            .. runs.Take(10).Select(r => r with { Effort = "high" }),
            .. runs.Skip(10).Take(10).Select(r => r with { Effort = "low" }),
            // "b" lists no effort, so the one recorded for it means nothing.
            .. runs.Skip(20).Select(r => r with { Effort = "high" }),
        ];
        WorkerEntry[] workers = [Worker("a") with { Efforts = ["low", "medium", "high"] }, Worker("b")];

        var before = await Suggest(new Source(runs), workers);
        var after = await Suggest(new Source(withEffort), workers);

        Assert.Null(before!.Efforts);
        Assert.Equal(before.EligibleArms, after!.EligibleArms);
        Assert.Equal(before.Propensities, after.Propensities);
        Assert.Equal(before.SuggestedArm, after.SuggestedArm);
        Assert.Equal([("a", "low"), ("a", "high")], after.Efforts!.Select(e => (e.ArmId, e.Effort)));
        var (low, high) = (after.Efforts![0], after.Efforts[1]);
        Assert.Equal(0, low.Succeeded);
        Assert.Equal(high.Runs, high.Succeeded, 9);
        // Shrunk to the arm's own rate, so never 0 or 1.
        Assert.True(0 < low.Mean && low.Mean < 0.5 && 0.5 < high.Mean && high.Mean < 1);
    }

    [Fact]
    public async Task A_dominant_arm_gets_the_highest_propensity()
    {
        var source = new Source([.. Runs("a", false, 30), .. Runs("b", true, 30), .. Runs("c", false, 30)]);

        var trace = await Suggest(source, [Worker("a"), Worker("b"), Worker("c")]);

        Assert.Equal("b", trace!.Propensities.MaxBy(p => p.Value).Key);
        Assert.True(trace.Propensities["b"] > 0.9);
    }

    [Fact]
    public async Task A_new_repository_inherits_the_global_record()
    {
        var source = new Source([.. Runs("a", false, 30), .. Runs("b", true, 30)]);

        var trace = await Suggest(source, [Worker("a"), Worker("b")], repo: "new");

        Assert.True(trace!.Propensities["b"] > 0.9);

        var stats = ScopedArmStats.Build([.. Runs("b", true, 30)], Now, 21);
        var selection = new HierarchicalBanditSelector().Select([Arm("b")], stats.Get, "new", "change", new Random(7));
        var diagnostic = selection.Diagnostics["b"];
        Assert.Equal(0, diagnostic.EffN);
        Assert.True(diagnostic.Mean > 0.9);
    }

    [Fact]
    public async Task Without_observations_there_is_still_a_suggestion()
    {
        var source = new Source();

        var trace = await Suggest(source, [Worker("dsh"), Worker("codex")], apply: true);

        Assert.NotNull(trace);
        Assert.Equal(["dsh", "codex"], trace.EligibleArms);
        Assert.Equal(2, trace.Propensities.Count);
        Assert.Contains(trace.SuggestedArm, trace.EligibleArms);
        Assert.True(trace.SuggestedPropensity > 0);
        Assert.True(trace.Applied);
        Assert.Equal(("bandit-v1", "change", "old", 42), (trace.PolicyVersion, trace.TaskKind, trace.RepoKey, trace.PromptChars));
        Assert.Equal(Now.AddDays(-30), source.Since);
    }

    [Fact]
    public async Task Each_model_is_an_arm_and_direct_workers_are_not()
    {
        var trace = await Suggest(new Source(),
            [Worker("Agy", ["Gemini-4", "sonnet"]), Worker("dsh"), Worker("claude", ["opus"], direct: true)]);

        Assert.Equal(["agy:gemini-4", "agy:sonnet", "dsh"], trace!.EligibleArms);
        Assert.False(trace.Applied);
    }

    [Fact]
    public async Task Only_direct_workers_give_no_suggestion()
    {
        Assert.Null(await Suggest(new Source(), [Worker("claude", direct: true)]));
        Assert.Null(await Suggest(new Source(), []));
    }

    [Fact]
    public async Task Quota_pressure_lowers_the_propensity()
    {
        var source = new Source([.. Runs("a", true, 30), .. Runs("b", true, 30)]);
        var signals = new RouteSignals([new QuotaSignal("a", 90, "week", null), new QuotaSignal("b", 75, "week", null)], []);

        var trace = await Suggest(source, [Worker("a", quotaSource: "a"), Worker("b", quotaSource: "b")], signals);

        Assert.True(trace!.Propensities["b"] > 0.9);
    }

    private static WorkerEntry Billed(string name, WorkerBilling billing) =>
        Worker(name) with { Billing = billing };

    private static ArmObservation[] Paid(string worker, int count) =>
        [.. Enumerable.Range(0, count).Select(_ =>
            new ArmObservation(worker, worker, null, "change", "old", true, 0.5m, 1000, Now.AddDays(-1)))];

    [Fact]
    public async Task A_subscription_worker_costs_nothing_against_a_paid_one_with_the_same_success()
    {
        var source = new Source([.. Paid("codex", 40), .. Paid("dsh", 40)]);

        var trace = await Suggest(source, [Billed("codex", WorkerBilling.Subscription), Billed("dsh", WorkerBilling.Money)]);

        Assert.True(trace!.Propensities["codex"] > trace.Propensities["dsh"]);
    }

    [Fact]
    public void Peak_multiplier_is_applied_only_inside_a_peak_window()
    {
        var price = new ModelPrice();
        var peak = new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero); // a Tuesday, 02:00 UTC
        var off = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(2m, PriceCalculator.PeakMultiplier(price, peak));
        Assert.Equal(1m, PriceCalculator.PeakMultiplier(price, off));
    }

    [Fact]
    public void Selecting_among_eight_arms_takes_under_five_milliseconds()
    {
        var arms = Enumerable.Range(0, 8).Select(i => Arm($"arm{i}")).ToList();
        var selector = new HierarchicalBanditSelector(samples: 1000);
        var rng = new Random(7);

        // The best of several runs: the rest of the suite competes for the processor.
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < 50; i++)
        {
            var watch = Stopwatch.StartNew();
            selector.Select(arms, (_, _) => (3, 2), "repo", "change", rng);
            watch.Stop();
            if (watch.Elapsed < best)
                best = watch.Elapsed;
        }

        // The 5 ms budget is for optimized code; a Debug build takes about as long as that on its own.
#if DEBUG
        var budget = TimeSpan.FromMilliseconds(50);
#else
        var budget = TimeSpan.FromMilliseconds(5);
#endif
        Assert.True(best < budget, $"Select took {best.TotalMilliseconds} ms");
    }
}
