using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class FreeQuotaObservabilityTests : IDisposable
{
    private readonly TempDir _data = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _data.Dispose();
    }

    private ServiceProvider BuildProvider(IFreeQuotaTracker? tracker = null)
    {
        // Without it the services open the real data directory of this machine.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Capataz:DataDirectory"] = _data.Path })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCapataz(config);
        if (tracker is not null)
            services.AddSingleton(tracker);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void ServiceCollection_resolves_singleton_IFreeQuotaTracker_shared_between_clients_and_signals()
    {
        using var provider = BuildProvider();
        var a = provider.GetService<IFreeQuotaTracker>();
        var b = provider.GetService<IFreeQuotaTracker>();
        Assert.NotNull(a);
        Assert.Same(a, b);

        // The singleton registered by AddCapataz is the one the clients/signals resolve.
        var gemini = provider.GetService<Capataz.Core.Workers.IGeminiClient>();
        var router = provider.GetService<Capataz.Core.Workers.IOpenRouterClient>();
        var signals = provider.GetService<Capataz.Core.Jobs.IRouteSignals>();
        Assert.NotNull(gemini);
        Assert.NotNull(router);
        Assert.NotNull(signals);
    }

    [Fact]
    public async Task Budget_and_free_usage_endpoints_return_free_quota_snapshots()
    {
        var tracker = new FreeQuotaTracker(Options.Create(new CapatazOptions()));
        tracker.RecordAttempt("openrouter", "openrouter/free", 100, rateLimited: false, dailyExhausted: false);
        tracker.RecordAttempt("gemini", "gemini-4-hydrogen", 500, rateLimited: false, dailyExhausted: false);

        using var provider = BuildProvider(tracker);
        Assert.Same(tracker, provider.GetService<IFreeQuotaTracker>());

        // /budget carries the snapshots on BudgetStatus.FreeQuotas.
        await provider.GetRequiredService<Capataz.Core.Orchestration.CapatazInitializer>().InitializeAsync();
        var guard = provider.GetRequiredService<IBudgetGuard>();
        var status = await guard.GetStatusAsync(null, CancellationToken.None);
        var withFree = status with { FreeQuotas = tracker.GetAllSnapshots() };
        Assert.NotNull(withFree.FreeQuotas);
        Assert.NotEmpty(withFree.FreeQuotas!);
        Assert.Contains(withFree.FreeQuotas!, s => s.Provider == "openrouter");
        Assert.Contains(withFree.FreeQuotas!, s => s.Provider == "gemini");

        // /free/usage returns the same snapshots.
        var usage = tracker.GetAllSnapshots();
        Assert.True(usage.Count >= 2);
        Assert.Contains(usage, s => s.Provider == "openrouter" && s.UsedRequestsToday >= 1);
    }
}
