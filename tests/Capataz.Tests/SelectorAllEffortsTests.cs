using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class SelectorAllEffortsTests
{
    private sealed class Catalog(IReadOnlyList<WorkerEntry> entries) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => entries;
        public WorkerEntry Get(string name) => entries.First(e => e.Name == name);

        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct,
            int? promptTokens = null) =>
            Task.FromResult(new Eligibility(entries.Where(e => candidates.Contains(e.Name)).ToList(), []));
    }

    private static readonly WorkerEntry Claude = new("claude", "claude", WorkerBilling.Subscription, Shell: false,
        Network: false, Models: ["haiku", "sonnet", "opus"], Efforts: ["low", "medium", "high", "xhigh", "max"],
        CostRank: 50, QuotaSource: null, NeedsPlan: false, Direct: true, CheapRepair: false, AnswersInPlace: false);

    private static async Task<IReadOnlyList<RouteCandidate>> Ranked(bool weigh, RouteAction action)
    {
        var options = new CapatazOptions();
        if (weigh)
            options.Router.Multidimensional.Actions[action.ToString()] =
                new ActionPolicyOptions { WeighAllEfforts = true, WeighAllModels = true };
        var selector = Build.UnifiedRouteSelector(new Catalog([Claude]), Options.Create(options));
        var result = await selector.SelectAsync(new RouteSelectionRequest(action, "repo", ["claude"]), CancellationToken.None);
        return result.Ranked.Select(r => r.Candidate).ToList();
    }

    [Theory]
    [InlineData(RouteAction.Direct)]
    [InlineData(RouteAction.Subtask)]
    [InlineData(RouteAction.Answer)]
    public async Task Flags_on_weigh_every_model_and_effort(RouteAction action)
    {
        var c = await Ranked(true, action);
        Assert.Contains(c, x => x.Model == "opus" && x.Effort == "high");
        Assert.Contains(c, x => x.Model == "haiku" && x.Effort == "low");
        Assert.Equal(15, c.Count);
    }

    [Fact]
    public async Task Flags_off_keep_the_narrow_matrix()
    {
        var c = await Ranked(false, RouteAction.Direct);
        Assert.DoesNotContain(c, x => x.Model == "haiku");
        Assert.All(c, x => Assert.Contains(x.Effort, new[] { "low" }));
    }
}
