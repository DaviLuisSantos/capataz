using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Stats;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Routing;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Budget, quota, usage, health and statistics.</summary>
    private static void AddBudget(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IQuotaReservations, QuotaReservations>();
        services.AddSingleton<IQuotaWeights>(sp => new QuotaWeightsService(
            store: sp.GetRequiredService<IEventStore>(), options: sp.GetRequiredService<IOptions<CapatazOptions>>(), time: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IBudgetGuard>(sp => new BudgetGuard(
            store: sp.GetRequiredService<IEventStore>(), options: sp.GetRequiredService<IOptions<CapatazOptions>>(), time: TimeProvider.System,
            reservations: sp.GetRequiredService<IQuotaReservations>(), telemetry: sp.GetRequiredService<RateLimitTelemetry>(),
            quotaWeights: sp.GetRequiredService<IQuotaWeights>(), claudeUsage: sp.GetRequiredService<ClaudeUsageReader>()));
        services.AddSingleton<IStatsService, StatsService>();
        services.AddSingleton<IAdvisorReportService, AdvisorReportService>();
        services.AddSingleton<Capataz.Core.Stats.ITrajectoryShadow, Capataz.Core.Stats.TrajectoryShadow>();
        services.AddSingleton<IPairedReportService, PairedReportService>();
        services.AddSingleton<IGoldenService, GoldenService>();
        services.AddSingleton<IGoldenEval, GoldenEval>();
        services.AddSingleton(sp =>
        {
            var executable = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Lead.Executable;
            var directory = sp.GetRequiredService<DataPaths>().Root;
            return new ClaudeUsageReader(
                fetch: ct => ClaudeUsageReader.RunClaudeAsync(executable, directory, ct), time: TimeProvider.System,
                telemetry: sp.GetRequiredService<RateLimitTelemetry>(),
                loggedIn: ct => ClaudeAuth.IsLoggedInAsync(executable, directory, ct));
        });
        services.AddSingleton(sp =>
        {
            var executable = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.CodexExecutable;
            var directory = sp.GetRequiredService<DataPaths>().Root;
            var client = sp.GetService<CodexAppServerClient>();
            return new CodexUsageReader(ct => CodexUsageReader.RunCodexAsync(executable, directory, ct, client), TimeProvider.System);
        });
        services.AddSingleton(sp =>
        {
            // With agy profiles the quota comes from the profiles' executable; otherwise from whichever configured
            // command or ACP worker runs `agy`, under any name.
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            var executable = o.Antigravity.Profiles.Count > 0
                ? o.Antigravity.Executable
                : o.Workers.Values
                    .Select(w => w.Command?.Executable)
                    .FirstOrDefault(e => string.Equals(Path.GetFileNameWithoutExtension(e), "agy", StringComparison.OrdinalIgnoreCase))
                    ?? o.AcpWorkers.Values
                        .Select(w => w.Executable)
                        .FirstOrDefault(e => string.Equals(Path.GetFileNameWithoutExtension(e), "agy", StringComparison.OrdinalIgnoreCase));
            var directory = sp.GetRequiredService<DataPaths>().Root;
            return new AntigravityUsageReader(
                async ct => executable is null ? null : await AntigravityUsageReader.RunAgyAsync(executable, directory, ct),
                TimeProvider.System);
        });
        // One instance: the signals of the router and the past runs of the bandit come from the same reader.
        services.AddSingleton<WorkerHistory>();
        services.AddSingleton<IWorkerHistory>(sp => sp.GetRequiredService<WorkerHistory>());
        services.AddSingleton<IArmStatsSource>(sp => sp.GetRequiredService<WorkerHistory>());
        // The bandit's paced cost weight survives a restart, in a file next to the database.
        services.AddSingleton<ILambdaPacer>(sp => new LambdaPacer(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(), budget: sp.GetRequiredService<IBudgetGuard>(),
            path: Path.Combine(sp.GetRequiredService<DataPaths>().Root, "lambda.json"), time: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IDuelSource, DuelHistory>();
        services.AddSingleton<IApprovedJobs, ApprovedJobs>();
        // Local hashed TF-IDF; an ONNX sentence embedder can replace it here (see ITaskEmbedder).
        services.AddSingleton<ITaskEmbedder>(HashedTextEmbedder.Default);
        services.AddSingleton<BanditAdvisor>();
        // The keys are the catalog's quota sources; their order is the order of the quotas shown.
        services.AddSingleton<IRouteSignals>(sp => new RouteSignalsProvider(
            sources: new Dictionary<string, IUsageSource>
            {
                ["claude"] = sp.GetRequiredService<ClaudeUsageReader>(),
                ["codex"] = sp.GetRequiredService<CodexUsageReader>(),
                ["antigravity"] = sp.GetRequiredService<AntigravityUsageReader>(),
            },
            history: sp.GetRequiredService<IWorkerHistory>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value,
            quotaLog: new QuotaLog(sp.GetRequiredService<IEventStore>()),
            time: sp.GetRequiredService<TimeProvider>(),
            reservations: sp.GetRequiredService<IQuotaReservations>(),
            logger: sp.GetRequiredService<ILogger<RouteSignalsProvider>>(),
            freeQuota: sp.GetRequiredService<IFreeQuotaTracker>()));
        // The auth/billing openings survive a restart, in a file next to the database.
        services.AddSingleton<IHealthStore>(sp =>
            new FileHealthStore(Path.Combine(sp.GetRequiredService<DataPaths>().Root, "health.json")));
        services.AddSingleton<IWorkerHealth>(sp => new WorkerHealthTracker(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetRequiredService<TimeProvider>(),
            store: sp.GetRequiredService<IHealthStore>(),
            telemetry: sp.GetRequiredService<RateLimitTelemetry>()));
        services.AddSingleton<IFreeQuotaTracker, FreeQuotaTracker>();
        // One instance: the worker check and the usage icons share its cached reading.
        services.AddSingleton(sp =>
            new DeepSeekBalance(options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh, time: sp.GetRequiredService<TimeProvider>()));
        // What the Anthropic key spent this month survives a restart, in a file next to the database.
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>();
            return new AnthropicSpend(() => o.Value.Anthropic.MonthlyLimitUsd,
                Path.Combine(sp.GetRequiredService<DataPaths>().Root, "anthropic-spend.json"), sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton<IWorkerBalance>(sp =>
            new ProviderBalances(sp.GetRequiredService<DeepSeekBalance>(), sp.GetRequiredService<AnthropicSpend>()));
        // Singletons: both keep the cache of their background readings.
        services.AddSingleton(sp => new UsageMeters(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Usage, sp.GetRequiredService<DataPaths>().Root,
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<QuotaHistory>();
        services.AddSingleton(sp =>
        {
            var openRouter = sp.GetRequiredService<IOpenRouterClient>() as OpenRouterClient;
            var deepSeek = sp.GetRequiredService<DeepSeekBalance>();
            return new UsageCatalog(
                options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value, workers: sp.GetRequiredService<IWorkerCatalog>(),
                claude: sp.GetRequiredService<ClaudeUsageReader>(), codex: sp.GetRequiredService<CodexUsageReader>(),
                antigravity: sp.GetRequiredService<AntigravityUsageReader>(), freeQuota: sp.GetRequiredService<IFreeQuotaTracker>(),
                budget: sp.GetRequiredService<IBudgetGuard>(), meters: sp.GetRequiredService<UsageMeters>(),
                openRouterKey: async ct => openRouter is null ? null : await openRouter.GetKeyUsageAsync(ct).ConfigureAwait(false),
                deepSeekAmounts: deepSeek.AmountsAsync, time: sp.GetRequiredService<TimeProvider>(), history: sp.GetRequiredService<QuotaHistory>(),
                anthropic: sp.GetRequiredService<AnthropicSpend>());
        });
        // One instance: it holds the Claude call reservations of the running repairs.
        services.AddSingleton<Capataz.Core.Stats.IRepairStats, Capataz.Core.Stats.RepairStats>();
    }
}
