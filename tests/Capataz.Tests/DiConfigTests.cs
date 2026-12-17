using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The wiring of the server: the services added by the speed and routing work resolve, and the new defaults are on.</summary>
public sealed class DiConfigTests : IDisposable
{
    private readonly CapatazFactory _factory = new();
    private WebApplicationFactory<Program>? _host;

    public void Dispose()
    {
        _host?.Dispose();
        _factory.Dispose();
    }

    private IServiceProvider Start()
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.Configure<CapatazOptions>(o =>
            {
                o.Antigravity.Profiles["agy-sonnet"] = new AntigravityProfileOptions { Model = "claude-sonnet-5-5-low", CostRank = 30 };
                o.Antigravity.Profiles["agy-gemini"] = new AntigravityProfileOptions { Model = "gemini-3-pro", CostRank = 40 };
            })));
        // Starts the server (its hosted services) before the services are used.
        _host.CreateClient();
        return _host.Services;
    }

    [Fact]
    public void The_new_services_resolve_and_the_agy_profiles_become_workers()
    {
        var sp = Start();

        Assert.NotNull(sp.GetRequiredService<RateLimitTelemetry>());
        Assert.NotNull(sp.GetRequiredService<ProcessSlots>());
        Assert.NotNull(sp.GetRequiredService<AcpProcessPool>());
        Assert.NotNull(sp.GetRequiredService<JobSummaryCache>());
        Assert.Same(sp.GetRequiredService<JobSummaryCache>(), sp.GetRequiredService<JobSummaryCache>());
        Assert.NotNull(sp.GetRequiredService<IRepairEngine>());
        Assert.NotNull(sp.GetRequiredService<DirectAnswerer>());
        Assert.NotNull(sp.GetRequiredService<IDiffCritic>());
        Assert.NotNull(sp.GetRequiredService<IRouter>());
        Assert.NotNull(sp.GetRequiredService<JobRunner>());
        Assert.NotNull(sp.GetRequiredService<JobService>());
        Assert.NotNull(sp.GetRequiredService<JobMerger>());
        Assert.NotNull(sp.GetRequiredService<JobBaseSyncer>());

        var registry = sp.GetRequiredService<WorkerRegistry>();
        Assert.IsType<AcpWorker>(registry.Find("agy-sonnet"));
        Assert.IsType<AcpWorker>(registry.Find("agy-gemini"));
        Assert.Equal("gemini-3-pro", ((IWorkerDefaults)registry.Find("agy-gemini")!).DefaultModel);
        Assert.Equal("agy", ((IExecutableWorker)registry.Find("agy-gemini")!).Executable);
        // The test factory swaps the lead for a fake, so only its resolution is checked here.
        Assert.NotNull(sp.GetRequiredService<ILead>());
    }

    /// <summary>A forgotten registration fails here: every service of ours, not a hand-picked list.</summary>
    [Fact]
    public void Every_registered_service_resolves()
    {
        IServiceCollection? registered = null;
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => registered = services));
        _host.CreateClient();

        var ours = registered!
            .Where(d => !d.IsKeyedService && !d.ServiceType.IsGenericTypeDefinition)
            .Select(d => d.ServiceType)
            .Where(t => t.Namespace?.StartsWith("Capataz", StringComparison.Ordinal) == true)
            // Optional by design: null unless CodexUseAppServer is on.
            .Where(t => t != typeof(CodexAppServerClient))
            .Distinct()
            .ToList();
        Assert.True(ours.Count > 50, $"only {ours.Count} services found");
        using var scope = _host.Services.CreateScope();
        foreach (var type in ours)
            Assert.NotNull(scope.ServiceProvider.GetRequiredService(type));
        Assert.NotEmpty(_host.Services.GetServices<IHostedService>());
    }

    [Fact]
    public void The_configured_model_lists_replace_the_defaults()
    {
        _factory.Settings["Capataz:OpenRouter:Models:0"] = "vendor/one:free";
        _factory.Settings["Capataz:OpenCode:Models:0"] = "openrouter/vendor/two:free";

        var options = Start().GetRequiredService<IOptions<CapatazOptions>>().Value;

        Assert.Equal(["vendor/one:free"], options.OpenRouter.Models);
        Assert.Equal(["openrouter/vendor/two:free"], options.OpenCode.Models);
    }

    [Fact]
    public void Without_configured_lists_the_default_models_stay()
    {
        var options = Start().GetRequiredService<IOptions<CapatazOptions>>().Value;

        Assert.Equal(new OpenRouterOptions().Models, options.OpenRouter.Models);
        Assert.Equal(new OpenCodeOptions().Models, options.OpenCode.Models);
    }

    [Fact]
    public void The_opencode_worker_is_registered_only_when_enabled()
    {
        var sp = Start();

        Assert.NotNull(sp.GetRequiredService<IOpenRouterClient>());
        Assert.Null(sp.GetRequiredService<WorkerRegistry>().Find("opencode"));
    }

    [Fact]
    public void The_enabled_opencode_worker_is_registered_when_its_executable_resolves()
    {
        _factory.Settings["Capataz:OpenCode:Enabled"] = "true";
        _factory.Settings["Capataz:OpenCode:Executable"] = "dotnet";

        var sp = Start();

        Assert.IsType<OpenCodeWorker>(sp.GetRequiredService<WorkerRegistry>().Find("opencode"));
    }

    [Fact]
    public void The_app_server_client_exists_only_when_configured()
    {
        var sp = Start();

        Assert.Null(sp.GetService<CodexAppServerClient>());
    }

    [Fact]
    public void The_speed_defaults_are_on()
    {
        var sp = Start();

        var options = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
        Assert.Equal("hybrid", options.Router.Advisor);
        Assert.True(options.Repair.CleanCrossFamilyReset);
        Assert.True(options.WarmPool);
        Assert.True(sp.GetRequiredService<Verifier>().WarmPool);
        Assert.True(options.FastGate);
        Assert.True(options.PrewarmOnPlan);
        Assert.True(options.Memory.Enabled);
        Assert.Equal("auto", options.Mergiraf);
    }

    [Fact]
    public void The_quota_services_resolve_and_the_new_options_have_their_defaults()
    {
        var sp = Start();

        Assert.Same(sp.GetRequiredService<IQuotaReservations>(), sp.GetRequiredService<IQuotaReservations>());
        Assert.NotNull(sp.GetRequiredService<IBudgetGuard>());
        Assert.NotNull(sp.GetRequiredService<IWorkerHealth>());
        Assert.NotNull(sp.GetRequiredService<JobScheduler>());
        Assert.NotNull(sp.GetRequiredService<JobRunner>());
        Assert.NotNull(sp.GetRequiredService<IModelPolicy>());

        var options = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
        Assert.True(options.TestGuard);
        Assert.Equal(5, options.InterruptGraceSeconds);
        Assert.Equal(18000, options.CircuitBreaker.QuotaExhaustedMaxSeconds);
        Assert.Equal(691200, options.CircuitBreaker.QuotaKnownResetMaxSeconds);
        Assert.Equal(["dsh", "copilot", "gemini"], options.Budget.MoneyWorkers);
        Assert.Equal(7, options.Repair.HalfLifeDays);
        Assert.Equal(3, options.Repair.RetestAfterDays);
        Assert.Equal(0.95, options.Budget.SubscriptionWindowThreshold);
        Assert.Equal(TimeSpan.FromSeconds(5), Capataz.Core.Processes.ProcessRunner.InterruptGrace);
    }

    [Fact]
    public void The_repo_memory_services_resolve()
    {
        var sp = Start();

        Assert.NotNull(sp.GetRequiredService<Capataz.Core.Memory.IRepoMemoryStore>());
        Assert.NotNull(sp.GetRequiredService<Capataz.Core.Memory.RepoMemoryConsolidator>());
        Assert.NotNull(sp.GetRequiredService<Capataz.Core.Git.WorktreeManager>());
        Assert.Contains(sp.GetServices<IHostedService>(), s => s is RepoMemoryService);
    }
}
