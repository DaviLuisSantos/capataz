using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RoutingGenericSelectorTests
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

    private static UnifiedRouteSelector Selector(IWorkerCatalog catalog, CapatazOptions? options = null) =>
        Build.UnifiedRouteSelector(catalog, Options.Create(options ?? new CapatazOptions()));

    private static CapatazOptions WeighAllOptions()
    {
        var o = new CapatazOptions();
        var acts = o.Router.Multidimensional.Actions;
        foreach (var a in new[] { "Direct", "Subtask", "Answer", "Plan" })
        {
            if (!acts.TryGetValue(a, out var p)) acts[a] = p = new ActionPolicyOptions();
            p.WeighAllModels = true;
        }
        return o;
    }

    [Fact]
    public async Task ModelCostWeights_PricesHaikuCheaperThanSonnetAndOpus()
    {
        var options = WeighAllOptions();
        var result = await Selector(new Catalog([WorkerDefaults.Resolve("claude", options)]), options)
            .SelectAsync(new RouteSelectionRequest(RouteAction.Subtask, "repo", ["claude"]), CancellationToken.None);
        Assert.True(result.Found);
        double Cost(string m) => result.Ranked.First(r => r.Candidate.Model == m && r.Candidate.Effort == "low").EffectiveCost;
        Assert.True(Cost("haiku") < Cost("sonnet"), $"haiku {Cost("haiku")} sonnet {Cost("sonnet")}");
        Assert.True(Cost("sonnet") < Cost("opus"), $"sonnet {Cost("sonnet")} opus {Cost("opus")}");
    }

    [Fact]
    public async Task ComplexityFloor_FiltersLowTierOnComplexAndAllowsCheapOnTrivial()
    {
        var options = WeighAllOptions();
        var selector = Selector(new Catalog([WorkerDefaults.Resolve("claude", options)]), options);

        var complex = await selector.SelectAsync(
            new RouteSelectionRequest(RouteAction.Subtask, "repo", ["claude"], Complexity: "complex"), CancellationToken.None);
        Assert.True(complex.Found);
        Assert.Equal("opus", complex.Selected!.Model);
        Assert.All(complex.Ranked, r => Assert.True(r.QualityEstimate >= 0.86 || r.Candidate.Model == "opus",
            $"{r.Candidate.Model}/{r.Candidate.Effort} q={r.QualityEstimate}"));

        var trivial = await selector.SelectAsync(
            new RouteSelectionRequest(RouteAction.Subtask, "repo", ["claude"], Complexity: "trivial"), CancellationToken.None);
        Assert.True(trivial.Found);
        // Haiku (prior *) at low effort likely ~0.8 >=0.65 so present in Ranked
        Assert.Contains(trivial.Ranked, r => r.Candidate.Model == "haiku");
    }

    [Fact]
    public async Task CacheBonus_ScalesWithPromptTokens()
    {
        var options = new CapatazOptions();
        var selector = Selector(new Catalog([WorkerDefaults.Resolve("claude", options)]), options);
        // Use a candidate that will be Previous tuple: need discover a ranked tuple first
        var cold = await selector.SelectAsync(new RouteSelectionRequest(RouteAction.Subtask, "repo", ["claude"]), CancellationToken.None);
        Assert.True(cold.Found);
        var top = cold.Ranked[0];
        RouteSelectionRequest Req(int tokens) => new(RouteAction.Subtask, "repo", ["claude"],
            PromptTokens: tokens, PreviousProvider: top.Candidate.Provider, PreviousModel: top.Candidate.Model, PreviousEffort: top.Candidate.Effort);
        var small = await selector.SelectAsync(Req(5_000), CancellationToken.None);
        var large = await selector.SelectAsync(Req(60_000), CancellationToken.None);
        var s = small.Ranked.First(r => r.Candidate.Provider == top.Candidate.Provider && r.Candidate.Model == top.Candidate.Model && r.Candidate.Effort == top.Candidate.Effort);
        var l = large.Ranked.First(r => r.Candidate.Provider == top.Candidate.Provider && r.Candidate.Model == top.Candidate.Model && r.Candidate.Effort == top.Candidate.Effort);
        Assert.True(s.CacheBonus > 0, $"small cache {s.CacheBonus}");
        Assert.True(l.CacheBonus > s.CacheBonus, $"large {l.CacheBonus} small {s.CacheBonus}");
    }
}
