using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class FreeFirstRoutingPolicyTests
{
    private sealed class Catalog(IReadOnlyList<WorkerEntry> entries) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => entries;
        public WorkerEntry Get(string name) =>
            entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? WorkerDefaults.Resolve(name, new CapatazOptions());
        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct,
            int? promptTokens = null) =>
            Task.FromResult(new Eligibility(
                entries.Where(e => candidates.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList(), []));
    }

    private sealed class Signals(IReadOnlyList<QuotaSignal>? quotas = null) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals(quotas ?? [], []));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static WorkerEntry W(string name, int rank, WorkerBilling billing,
        string? quotaSource = null, bool needsPlan = false) =>
        new(name, name, billing, Shell: true, Network: true, [], [], rank, quotaSource,
            NeedsPlan: needsPlan, Direct: false, CheapRepair: false, AnswersInPlace: false);

    private static UnifiedRouteSelector Selector(IWorkerCatalog catalog, IRouteSignals? signals = null,
        CapatazOptions? options = null) =>
        Build.UnifiedRouteSelector(catalog, Options.Create(options ?? new CapatazOptions()), signals, null, null,
            new FixedTime(new DateTimeOffset(2026, 12, 13, 3, 0, 0, TimeSpan.Zero)));

    [Fact]
    public void ProviderRanking_prefers_free_worker_over_idle_subscription_for_simple_tasks()
    {
        var quotas = new[] { new QuotaSignal("codex", 10, "5h", null, UnderPace: true) };
        var workers = new[]
        {
            W("codex", 20, WorkerBilling.Subscription, quotaSource: "codex"),
            W("opencode", 5, WorkerBilling.Free, quotaSource: "openrouter"),
        };

        // Simple task: Free wins over the idle subscription even with PreferIdle on.
        var ranked = ProviderRanking.Rank(workers,
            new RankContext(Quotas: quotas, PreferIdle: true, Simple: true));
        Assert.Equal("opencode", ranked[0].Name);

        // Not simple: Free still beats idle subscription.
        var rankedComplex = ProviderRanking.Rank(workers,
            new RankContext(Quotas: quotas, PreferIdle: true, Simple: false));
        Assert.Equal("opencode", rankedComplex[0].Name);
    }

    [Fact]
    public void ProviderRanking_does_not_apply_LeadPlanPenalty_when_LeadIsFree()
    {
        var worker = W("dsh", 10, WorkerBilling.Money, needsPlan: true);
        Assert.Equal(50, ProviderRanking.EffectiveCost(worker, new RankContext()), 6);
        Assert.Equal(10, ProviderRanking.EffectiveCost(worker, new RankContext(LeadIsFree: true)), 6);
    }

    [Fact]
    public async Task UnifiedRouteSelector_picks_free_provider_when_quality_meets_floor_even_if_subscription_is_idle()
    {
        var options = new CapatazOptions();
        // Equal quality priors so only the Free-First bonus decides.
        options.Router.Multidimensional.QualityPriors["freesvc"] = new() { ["*"] = 0.6 };
        options.Router.Multidimensional.QualityPriors["codex"] = new() { ["*"] = 0.6 };

        var entries = new[]
        {
            W("codex", 5, WorkerBilling.Subscription, quotaSource: "codex"),
            W("freesvc", 5, WorkerBilling.Free, quotaSource: "openrouter"),
        };
        // Idle subscription: UnderPace -> idle price; free pool low use -> zero lambda.
        var signals = new Signals([new QuotaSignal("codex", 10, "5h", null, UnderPace: true)]);

        var result = await Selector(new Catalog(entries), signals, options)
            .SelectAsync(new RouteSelectionRequest(RouteAction.Scout, "repo", ["codex", "freesvc"]),
                CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("freesvc", result.Selected!.Provider);
    }

    [Fact]
    public async Task UnifiedRouteSelector_migrates_medium_tasks_to_free_pool_when_subscription_exceeds_WarnAtPercent()
    {
        var options = new CapatazOptions();
        options.Router.Multidimensional.QualityPriors["freesvc"] = new() { ["*"] = 0.6 };
        options.Router.Multidimensional.QualityPriors["codex"] = new() { ["*"] = 0.6 };

        var entries = new[]
        {
            W("codex", 5, WorkerBilling.Subscription, quotaSource: "codex"),
            W("freesvc", 5, WorkerBilling.Free, quotaSource: "openrouter"),
        };
        // Subscription at 95% (above avoid/warn): its lambda explodes, free pool wins.
        var signals = new Signals([new QuotaSignal("codex", 95, "5h", null, UnderPace: false)]);

        var result = await Selector(new Catalog(entries), signals, options)
            .SelectAsync(new RouteSelectionRequest(RouteAction.Subtask, "repo", ["codex", "freesvc"],
                Complexity: "medium"), CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("freesvc", result.Selected!.Provider);
    }

    [Fact]
    public async Task UnifiedRouteSelector_excludes_exhausted_free_provider_when_another_can_run()
    {
        var entries = new[]
        {
            W("codex", 5, WorkerBilling.Subscription, quotaSource: "codex"),
            W("freesvc", 5, WorkerBilling.Free, quotaSource: "openrouter"),
        };
        var signals = new Signals([new QuotaSignal("openrouter", 100, "24h", null, UnderPace: false)]);

        var result = await Selector(new Catalog(entries), signals)
            .SelectAsync(new RouteSelectionRequest(RouteAction.Scout, "repo", ["codex", "freesvc"]),
                CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("codex", result.Selected!.Provider);
        Assert.Contains(result.Excluded, e => e.Name == "freesvc" && e.Reason == WorkerExclusions.QuotaExhausted);
    }

    [Fact]
    public void IsFreeModel_recognizes_opencode_free_models_and_resolves_opencode_as_Free()
    {
        Assert.True(UnifiedRouteSelector.IsFreeModel("opencode/deepseek-v4.1-flash-free"));
        Assert.True(UnifiedRouteSelector.IsFreeModel("opencode/nemotron-3.5-lightning-free"));
        Assert.True(UnifiedRouteSelector.IsFreeModel("opencode/big-pickle"));

        var options = new CapatazOptions
        {
            OpenCode = new OpenCodeOptions
            {
                Enabled = true,
                Models =
                [
                    "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free",
                    "openrouter/google/gemma-4-31b-it:free",
                    "openrouter/openrouter/free",
                    "opencode/deepseek-v4.1-flash-free",
                    "opencode/big-pickle",
                    "opencode/nemotron-3.5-lightning-free",
                ],
            },
        };

        var entry = WorkerDefaults.Resolve(OpenCodeWorker.WorkerName, options);
        Assert.Equal(WorkerBilling.Free, entry.Billing);
        Assert.Equal(5, entry.CostRank);
    }
}
