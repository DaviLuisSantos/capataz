using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RoutingGenericMoneyTests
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

    private sealed class Budget(decimal spent) : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) => throw new NotSupportedException();
        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-12", 0, null, 0, 0, null, 0, null, false, false));
        public Task<decimal> MoneySpentAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            Task.FromResult(spent);
    }

    private static (CapatazOptions Options, UnifiedRouteSelector Selector) Setup(decimal spent)
    {
        var options = new CapatazOptions();
        options.Budget.MonthlyMoneyUsd = 100m;
        var catalog = new Catalog([WorkerDefaults.Resolve("dsh", options), WorkerDefaults.Resolve("claude", options)]);
        var selector = Build.UnifiedRouteSelector(catalog, Options.Create(options), budget: new Budget(spent));
        return (options, selector);
    }

    [Fact]
    public async Task MoneySpent_RaisesShadowPrice()
    {
        var (_, empty) = Setup(0m);
        var (_, near) = Setup(95m);
        var req = new RouteSelectionRequest(RouteAction.Plan, "repo", ["dsh", "claude"]);
        // Plan is protected, so Money worker not soft-blocked; compare its ShadowPrice in Ranked
        var a = await empty.SelectAsync(req, CancellationToken.None);
        var b = await near.SelectAsync(req, CancellationToken.None);
        Assert.True(a.Found && b.Found);
        var sa = a.Ranked.First(r => r.Candidate.Provider == "dsh").ShadowPrice;
        var sb = b.Ranked.First(r => r.Candidate.Provider == "dsh").ShadowPrice;
        Assert.True(sb > sa, $"near {sb} empty {sa}");
    }

    [Fact]
    public async Task MoneySpentNearLimit_SoftBlocksDirect()
    {
        var (_, near) = Setup(95m);
        var result = await near.SelectAsync(new RouteSelectionRequest(RouteAction.Direct, "repo", ["dsh", "claude"]), CancellationToken.None);
        Assert.True(result.Found);
        Assert.NotEqual("dsh", result.Selected!.Provider);
        Assert.DoesNotContain(result.Ranked, r => r.Candidate.Provider == "dsh");
    }
}
