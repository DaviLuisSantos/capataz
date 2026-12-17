using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>End-to-end Free-First scenarios over <see cref="UnifiedRouteSelector"/>.</summary>
public class FreeFirstRoutingIntegrationTests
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

    private static WorkerEntry W(string name, WorkerBilling billing, string? quotaSource = null, int rank = 5) =>
        new(name, name, billing, Shell: true, Network: true, [], [], rank, quotaSource,
            NeedsPlan: false, Direct: false, CheapRepair: false, AnswersInPlace: false);

    private static UnifiedRouteSelector Selector(IWorkerCatalog catalog, IReadOnlyList<QuotaSignal> quotas,
        CapatazOptions? options = null) =>
        Build.UnifiedRouteSelector(catalog, Options.Create(options ?? new CapatazOptions()), new Signals(quotas), null, null,
            new FixedTime(new DateTimeOffset(2026, 12, 13, 3, 0, 0, TimeSpan.Zero)));

    private static CapatazOptions EqualPriors()
    {
        var options = new CapatazOptions();
        foreach (var name in new[] { "codex", "openrouter", "gemini" })
            options.Router.Multidimensional.QualityPriors[name] = new() { ["*"] = 0.6 };
        return options;
    }

    [Fact]
    public async Task Simple_task_uses_free_pool_even_when_subscriptions_are_idle()
    {
        var entries = new[]
        {
            W("codex", WorkerBilling.Subscription, "codex"),
            W("openrouter", WorkerBilling.Free, "openrouter"),
            W("gemini", WorkerBilling.Free, "gemini"),
        };
        var quotas = new[] { new QuotaSignal("codex", 10, "5h", null, UnderPace: true) };

        var result = await Selector(new Catalog(entries), quotas, EqualPriors())
            .SelectAsync(new RouteSelectionRequest(RouteAction.Scout, "repo", ["codex", "openrouter", "gemini"]),
                CancellationToken.None);

        Assert.True(result.Found);
        Assert.True(result.Selected!.Provider is "openrouter" or "gemini");
    }

    [Fact]
    public async Task Medium_task_shifts_to_free_pool_when_subscription_hits_critical_reserve()
    {
        var entries = new[]
        {
            W("codex", WorkerBilling.Subscription, "codex"),
            W("openrouter", WorkerBilling.Free, "openrouter"),
        };
        // 95% >= CriticalReservePercent (92): subscription is soft-blocked for unprotected actions.
        var quotas = new[] { new QuotaSignal("codex", 95, "5h", null, UnderPace: false) };

        var result = await Selector(new Catalog(entries), quotas, EqualPriors())
            .SelectAsync(new RouteSelectionRequest(RouteAction.Subtask, "repo", ["codex", "openrouter"],
                Complexity: "medium"), CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("openrouter", result.Selected!.Provider);
    }

    [Fact]
    public async Task Daily_limit_on_openrouter_fails_over_cleanly_to_gemini_free()
    {
        var entries = new[]
        {
            W("openrouter", WorkerBilling.Free, "openrouter"),
            W("gemini", WorkerBilling.Free, "gemini"),
        };
        var quotas = new[] { new QuotaSignal("openrouter", 100, "24h", null, UnderPace: false) };

        var result = await Selector(new Catalog(entries), quotas, EqualPriors())
            .SelectAsync(new RouteSelectionRequest(RouteAction.Answer, "repo", ["openrouter", "gemini"]),
                CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("gemini", result.Selected!.Provider);
        Assert.Contains(result.Excluded, e => e.Name == "openrouter" && e.Reason == WorkerExclusions.QuotaExhausted);
    }

    [Fact]
    public async Task Exhausting_both_free_providers_falls_back_to_subscription()
    {
        var entries = new[]
        {
            W("codex", WorkerBilling.Subscription, "codex"),
            W("openrouter", WorkerBilling.Free, "openrouter"),
            W("gemini", WorkerBilling.Free, "gemini"),
        };
        var quotas = new[]
        {
            new QuotaSignal("openrouter", 100, "24h", null, UnderPace: false),
            new QuotaSignal("gemini", 100, "24h", null, UnderPace: false),
        };

        var result = await Selector(new Catalog(entries), quotas, EqualPriors())
            .SelectAsync(new RouteSelectionRequest(RouteAction.Scout, "repo", ["codex", "openrouter", "gemini"]),
                CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("codex", result.Selected!.Provider);
    }
}
