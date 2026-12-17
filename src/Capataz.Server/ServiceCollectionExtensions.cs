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

public static class ServiceCollectionExtensions
{
    /// <summary>Key of the worker used for repair escalation (Claude); tests replace it with a fake.</summary>
    public const string EscalationWorkerKey = "capataz-escalation";

    public static IServiceCollection AddCapataz(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CapatazOptions>().Bind(configuration.GetSection(CapatazOptions.Section));
        // The interrupt grace is process-wide: applied as soon as the options are first resolved.
        services.PostConfigure<CapatazOptions>(o =>
            Capataz.Core.Processes.ProcessRunner.InterruptGrace = TimeSpan.FromSeconds(Math.Max(0, o.InterruptGraceSeconds)));
        // The binder appends to a list that has defaults: every configured list replaces them instead.
        services.PostConfigure<CapatazOptions>(o => ConfiguredLists.Apply(o, configuration.GetSection(CapatazOptions.Section)));
        services.PostConfigure<CapatazOptions>(Capataz.Core.Profiles.Apply);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
            new DataPaths(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DataDirectory ?? DataPaths.DefaultRoot()));
        services.AddSingleton(sp => new RemoteToken(sp.GetRequiredService<DataPaths>().Root));
        services.AddDbContextFactory<CapatazDbContext>((sp, o) =>
            o.UseSqlite($"Data Source={sp.GetRequiredService<DataPaths>().DatabasePath}"));

        services.AddSingleton<TaskEventHub>();
        services.AddSingleton<ToolCallRecorder>();
        services.AddSingleton<RateLimitTelemetry>();
        // One warm `codex app-server` for the workers and the quota reading; absent unless configured.
        services.AddSingleton<CodexAppServerClient>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return o.CodexUseAppServer
                ? new CodexAppServerClient(
                    o.CodexExecutable, TimeSpan.FromSeconds(Math.Max(1, o.CodexAppServerIdleSeconds)),
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger<CodexAppServerClient>())
                : null!;
        });
        services.AddSingleton(sp => new AcpProcessPool(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<StartupConcurrency>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            var available = ConcurrencyPlanner.AvailableMemoryBytes();
            var concurrency = ConcurrencyPlanner.Decide(
                o.MaxConcurrency, o.AutoConcurrency, available, o.ConcurrencyReserveMb, o.ConcurrencyPerWorkerMb);
            sp.GetRequiredService<ILogger<TaskRunner>>().LogInformation(
                "Concurrency: {Concurrency} (configured {Configured}, auto {Auto}, free RAM {FreeMb} MB)",
                concurrency, o.MaxConcurrency, o.AutoConcurrency, available is null ? "unknown" : (available.Value / 1048576).ToString());
            return new StartupConcurrency(concurrency);
        });
        // The same limit as the task runner: repairs, direct answers and critics run processes outside the queue.
        services.AddSingleton(sp => new ProcessSlots(sp.GetRequiredService<StartupConcurrency>().Value));
        // Recalculates that limit while running, as the free RAM changes.
        services.AddSingleton<ConcurrencyMonitor>();
        services.AddSingleton<JobSummaryCache>();
        services.AddSingleton<IEventStore, SqliteEventStore>();
        services.AddSingleton<IQuotaReservations, QuotaReservations>();
        services.AddSingleton<IQuotaWeights>(sp => new QuotaWeightsService(
            sp.GetRequiredService<IEventStore>(), sp.GetRequiredService<IOptions<CapatazOptions>>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IBudgetGuard>(sp => new BudgetGuard(
            sp.GetRequiredService<IEventStore>(), sp.GetRequiredService<IOptions<CapatazOptions>>(), TimeProvider.System,
            sp.GetRequiredService<IQuotaReservations>(), sp.GetRequiredService<RateLimitTelemetry>(),
            sp.GetRequiredService<IQuotaWeights>(), sp.GetRequiredService<ClaudeUsageReader>()));
        services.AddSingleton<IStatsService, StatsService>();
        services.AddSingleton<IAdvisorReportService, AdvisorReportService>();
        services.AddSingleton<Capataz.Core.Stats.ITrajectoryShadow, Capataz.Core.Stats.TrajectoryShadow>();
        services.AddSingleton<IPairedReportService, PairedReportService>();
        services.AddSingleton<IGoldenService, GoldenService>();
        services.AddSingleton(sp =>
        {
            var executable = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Lead.Executable;
            var directory = sp.GetRequiredService<DataPaths>().Root;
            return new ClaudeUsageReader(
                ct => ClaudeUsageReader.RunClaudeAsync(executable, directory, ct), TimeProvider.System,
                sp.GetRequiredService<RateLimitTelemetry>());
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
            sp.GetRequiredService<IOptions<CapatazOptions>>(), sp.GetRequiredService<IBudgetGuard>(),
            Path.Combine(sp.GetRequiredService<DataPaths>().Root, "lambda.json"), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IDuelSource, DuelHistory>();
        services.AddSingleton<IApprovedJobs, ApprovedJobs>();
        // Local hashed TF-IDF; an ONNX sentence embedder can replace it here (see ITaskEmbedder).
        services.AddSingleton<ITaskEmbedder>(HashedTextEmbedder.Default);
        services.AddSingleton<BanditAdvisor>();
        // The keys are the catalog's quota sources; their order is the order of the quotas shown.
        services.AddSingleton<IRouteSignals>(sp => new RouteSignalsProvider(
            new Dictionary<string, IUsageSource>
            {
                ["claude"] = sp.GetRequiredService<ClaudeUsageReader>(),
                ["codex"] = sp.GetRequiredService<CodexUsageReader>(),
                ["antigravity"] = sp.GetRequiredService<AntigravityUsageReader>(),
            },
            sp.GetRequiredService<IWorkerHistory>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value,
            new QuotaLog(sp.GetRequiredService<IEventStore>()),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IQuotaReservations>(),
            sp.GetService<ILogger<RouteSignalsProvider>>(),
            sp.GetService<IFreeQuotaTracker>()));
        // The auth/billing openings survive a restart, in a file next to the database.
        services.AddSingleton<IHealthStore>(sp =>
            new FileHealthStore(Path.Combine(sp.GetRequiredService<DataPaths>().Root, "health.json")));
        services.AddSingleton<IWorkerHealth>(sp => new WorkerHealthTracker(
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IHealthStore>(),
            sp.GetRequiredService<RateLimitTelemetry>()));
        services.AddSingleton(new GitClient());
        services.AddSingleton(sp => new WorktreeManager(sp.GetRequiredService<GitClient>())
        {
            Mergiraf = WorktreeManager.ResolveMergiraf(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Mergiraf),
        });
        services.AddSingleton<IRepoMemoryStore, SqliteRepoMemoryStore>();
        services.AddSingleton<IWorkspaceStore, SqliteWorkspaceStore>();
        services.AddSingleton<IThreadMetadataStore, SqliteThreadMetadataStore>();
        services.AddSingleton<WorkspaceFileStore>();
        services.AddSingleton<WorkspaceInstructionsSynthesizer>();
        services.AddSingleton<ThreadTitleGenerator>();
        services.AddSingleton<IOllamaClient>(sp => new OllamaClient(
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetService<TimeProvider>()));
        services.AddSingleton<IFreeQuotaTracker, FreeQuotaTracker>();
        services.AddSingleton<IGeminiClient>(sp => new GeminiClient(
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetService<TimeProvider>(),
            freeQuota: sp.GetService<IFreeQuotaTracker>()));
        services.AddSingleton<IOpenRouterClient>(sp => new OpenRouterClient(
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetService<TimeProvider>(),
            freeQuota: sp.GetService<IFreeQuotaTracker>()));
        services.AddSingleton<IWebResearcher, GeminiWebResearcher>();
        services.AddSingleton<RepoMemoryConsolidator>();
        services.AddSingleton(new IssueReader());
        services.AddSingleton(sp => new RemoteChecker(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ProjectStore>();
        services.AddSingleton(FolderPickers.Create());
        // The tail must be able to hold what the repair prompts and job.verify.finished report.
        services.AddSingleton(sp => new Verifier(sp.GetRequiredService<WorktreeManager>())
        {
            TailLines = Math.Max(40, sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Repair.OutputTailLines),
            MaxConcurrentRuns = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.MaxConcurrentVerifications,
            WarmPool = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.WarmPool,
            DotnetSharedRestore = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DotnetSharedRestore,
            DotnetSlotArtifacts = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DotnetSlotArtifacts,
        });

        services.AddSingleton<IWorker>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            return new CodexWorker(
                new CodexWorkerOptions
                {
                    Executable = o.CodexExecutable,
                    Price = o.CodexPrice,
                    UseAppServer = o.CodexUseAppServer,
                    AppServerIdleSeconds = o.CodexAppServerIdleSeconds,
                    ReuseThreads = o.CodexAppServerReuseThreads,
                },
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<CodexAppServerClient>());
        });
        // One instance: the worker check and the usage icons share its cached reading.
        services.AddSingleton(sp =>
            new DeepSeekBalance(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh, time: sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IWorkerBalance>(sp => sp.GetRequiredService<DeepSeekBalance>());
        // Singletons: both keep the cache of their background readings.
        services.AddSingleton(sp => new UsageMeters(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Usage, sp.GetRequiredService<DataPaths>().Root,
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<QuotaHistory>();
        services.AddSingleton(sp =>
        {
            var openRouter = sp.GetService<IOpenRouterClient>() as OpenRouterClient;
            var deepSeek = sp.GetRequiredService<DeepSeekBalance>();
            return new UsageCatalog(
                sp.GetRequiredService<IOptions<CapatazOptions>>().Value, sp.GetRequiredService<IWorkerCatalog>(),
                sp.GetRequiredService<ClaudeUsageReader>(), sp.GetRequiredService<CodexUsageReader>(),
                sp.GetRequiredService<AntigravityUsageReader>(), sp.GetRequiredService<IFreeQuotaTracker>(),
                sp.GetRequiredService<IBudgetGuard>(), sp.GetRequiredService<UsageMeters>(),
                async ct => openRouter is null ? null : await openRouter.GetKeyUsageAsync(ct).ConfigureAwait(false),
                deepSeek.AmountsAsync, sp.GetRequiredService<TimeProvider>(), history: sp.GetRequiredService<QuotaHistory>());
        });
        services.AddSingleton<IWorker>(sp =>
            new DshWorker(sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh, sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<IWorkerBalance>()));
        if (configuration.GetValue($"{CapatazOptions.Section}:Gemini:Enabled", new CapatazOptions().Gemini.Enabled))
            services.AddSingleton<IWorker>(sp =>
                new GeminiWorker(sp.GetRequiredService<IOptions<CapatazOptions>>(), time: sp.GetRequiredService<TimeProvider>(),
                    freeQuota: sp.GetService<Capataz.Core.Budget.IFreeQuotaTracker>()));
        if (configuration.GetValue<bool>($"{CapatazOptions.Section}:{nameof(CapatazOptions.EnableFakeWorker)}"))
            services.AddSingleton<IWorker>(new FakeWorker());
        // Claude as a subtask worker: only a routed or explicit choice puts it in a job's allowed workers.
        services.AddSingleton<IWorker>(sp => sp.GetRequiredService<ClaudeWorker>());
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CapatazOptions>>().Value;
            var readable = ReadableOutside(sp.GetRequiredService<DataPaths>());
            IEnumerable<IWorker> allWorkers =
            [
                .. sp.GetServices<IWorker>(),
                // GitHub Copilot CLI over `copilot --acp`, only when enabled and its executable resolves.
                .. CopilotWorkers(o.Copilot, sp.GetRequiredService<TimeProvider>()),
                // OpenCode CLI over the free OpenRouter models, under the same condition.
                .. OpenCodeWorkers(o.OpenCode, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<DataPaths>()),
                // Workers declared only by configuration (Workers:<name>:Command); one with a built-in name replaces it.
                .. o.Workers
                    .Where(w => w.Value.Command is not null)
                    .Select(w => new CommandWorker(w.Key, w.Value.Command!)),
                .. o.AcpWorkers
                    .Where(w => !string.IsNullOrWhiteSpace(w.Value.Executable))
                    .Select(w => new AcpWorker(w.Key, w.Value, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AcpProcessPool>(), readable)),
                // One ACP worker (`agy acp`) per configured Antigravity profile (agy-sonnet, agy-gemini...).
                .. o.Antigravity.Profiles
                    .Select(w => new AcpWorker(w.Key,
                        AntigravityAcp.ToAcpOptions(o.Antigravity, w.Value),
                        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<AcpProcessPool>(), readable)),
            ];
            return new WorkerRegistry(allWorkers.Where(w => WorkerDefaults.IsEnabled(w.Name, o)));
        });
        services.AddSingleton<IWorkerCatalog, WorkerCatalog>();
        // One instance: it holds the Claude call reservations of the running repairs.
        services.AddSingleton<Capataz.Core.Stats.IRepairStats, Capataz.Core.Stats.RepairStats>();
        services.AddSingleton<Capataz.Core.Routing.IRouteSelector, Capataz.Core.Routing.UnifiedRouteSelector>();
        services.AddSingleton<Capataz.Core.Routing.IRouteShadowSink, Capataz.Core.Routing.EventStoreRouteShadowSink>();
        services.AddSingleton<IModelPolicy>(sp => new ModelPolicy(
            sp.GetService<IEventStore>(), sp.GetService<IOptions<CapatazOptions>>(), sp.GetService<IBudgetGuard>(),
            sp.GetService<IWorkerCatalog>(), sp.GetService<Capataz.Core.Stats.IRepairStats>(), sp.GetService<IWorkerHealth>(),
            sp.GetService<Capataz.Core.Routing.IRouteSelector>(), sp.GetService<Capataz.Core.Routing.IRouteShadowSink>()));

        services.AddSingleton<TaskQueue>();
        services.AddSingleton(sp => new DependencySync(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DependencySync, sp.GetRequiredService<WorktreeManager>()));
        services.AddSingleton<SharedWorktreePool>();
        services.AddSingleton<TaskOrchestrator>();
        services.AddSingleton<WorkerSteeringRegistry>();
        services.AddSingleton<SubtaskSteerer>();
        services.AddSingleton<McpApprovalBroker>();
        services.AddSingleton<TaskService>();
        services.AddSingleton<CapatazInitializer>();
        services.AddSingleton(sp =>
        {
            return new TaskRunner(
                sp.GetRequiredService<TaskQueue>(),
                sp.GetRequiredService<TaskOrchestrator>(),
                // As many loops as the ceiling; the current limit is enforced by the process slots.
                Math.Max(1, sp.GetRequiredService<IOptions<CapatazOptions>>().Value.MaxConcurrency),
                sp.GetRequiredService<ILogger<TaskRunner>>(),
                sp.GetRequiredService<ProcessSlots>());
        });

        services.AddSingleton<ILead>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<CapatazOptions>>();
            var telemetry = sp.GetRequiredService<RateLimitTelemetry>();
            var gemini = sp.GetService<IGeminiClient>();
            var openRouter = sp.GetService<IOpenRouterClient>();
            var workers = sp.GetService<WorkerRegistry>();
            return CreateLead(opts, opts.Value.Lead.Provider, telemetry, gemini, openRouter, workers)
                ?? CreateLead(opts, "claude", telemetry, gemini, openRouter, workers)
                ?? new ClaudeLead(opts.Value.Lead, telemetry);
        });
        services.AddSingleton<ISubtaskRunner, QueuedSubtaskRunner>();
        // The escalation worker is the registry's "claude" under its own key, so it can be replaced separately.
        services.AddSingleton(sp => new ClaudeWorker(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.ClaudeWorker, sp.GetRequiredService<RateLimitTelemetry>()));
        services.AddKeyedSingleton<IWorker>(EscalationWorkerKey, (sp, _) => sp.GetRequiredService<ClaudeWorker>());
        services.AddSingleton<IRepairEngine>(sp => new RepairEngine(
            sp.GetRequiredService<WorkerRegistry>(),
            sp.GetRequiredKeyedService<IWorker>(EscalationWorkerKey),
            sp.GetRequiredService<WorktreeManager>(),
            sp.GetRequiredService<Verifier>(),
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<DataPaths>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<IBudgetGuard>(),
            sp.GetRequiredService<DependencySync>(),
            sp.GetRequiredService<IModelPolicy>(),
            sp.GetRequiredService<IWorkerHealth>(),
            sp.GetRequiredService<ProcessSlots>(),
            sp.GetRequiredService<TaskEventHub>(),
            sp.GetRequiredService<IWorkerCatalog>(),
            recorder: sp.GetRequiredService<ToolCallRecorder>()));
        services.AddSingleton<JobIntegrator>();
        services.AddSingleton<JobVerifier>(sp => new JobVerifier(
            sp.GetRequiredService<Verifier>(),
            sp.GetRequiredService<WorktreeManager>(),
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<DataPaths>()));
        services.AddSingleton<WaveVerifier>();
        services.AddSingleton<JobScheduler>(sp => new JobScheduler(
            sp.GetRequiredService<ISubtaskRunner>(),
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<IRepairEngine>(),
            sp.GetService<IBudgetGuard>(),
            sp.GetService<IModelPolicy>(),
            sp.GetService<IWorkerCatalog>(),
            sp.GetService<IWorkerHealth>(),
            sp.GetService<WorktreeManager>(),
            sp.GetService<IOptions<CapatazOptions>>(),
            sp.GetService<IQuotaReservations>(),
            sp.GetService<IScout>(),
            sp.GetService<IDiffCritic>(),
            sp.GetService<WaveVerifier>(),
            sp.GetService<IQuotaWeights>(),
            sp.GetService<IRouteSelector>(),
            sp.GetService<IRouteShadowSink>(),
            sp.GetService<IWorkspaceStore>(),
            sp.GetRequiredService<DataPaths>()));
        // The runner escalates through the service, and the service starts the runner: the lazy handle breaks the cycle.
        services.AddSingleton(sp => new Lazy<JobService>(() => sp.GetRequiredService<JobService>()));
        services.AddSingleton<IJobEscalator, JobEscalator>();
        services.AddSingleton<DirectAnswerer>(sp => new DirectAnswerer(
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<TaskEventHub>(),
            sp.GetRequiredService<WorkerRegistry>(),
            sp.GetRequiredService<IWorkerCatalog>(),
            sp.GetRequiredService<IModelPolicy>(),
            sp.GetRequiredService<DataPaths>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DirectAnswerer>>(),
            sp.GetService<IWorkerHealth>(),
            sp.GetService<IBudgetGuard>(),
            sp.GetService<SharedWorktreePool>(),
            sp.GetService<ProcessSlots>(),
            sp.GetService<IWorkspaceStore>(),
            recorder: sp.GetRequiredService<ToolCallRecorder>(),
            approvals: sp.GetRequiredService<McpApprovalBroker>()));
        services.AddSingleton<GitSyncer>();
        services.AddSingleton(sp => new DiffCritic(
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetService<ILogger<DiffCritic>>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<IWorkerHealth>(),
            sp.GetService<IBudgetGuard>(),
            sp.GetService<ProcessSlots>(),
            sp.GetService<CodexAppServerClient>(),
            sp.GetService<IOllamaClient>(),
            sp.GetService<IGeminiClient>(),
            sp.GetService<IOpenRouterClient>(),
            sp.GetService<Capataz.Core.Routing.IRouteSelector>(),
            sp.GetService<Capataz.Core.Routing.IRouteShadowSink>(),
            sp.GetService<IWorkerCatalog>(),
            sp.GetService<WorkerRegistry>()));
        services.AddSingleton<IDiffCritic>(sp => sp.GetRequiredService<DiffCritic>());
        services.AddSingleton<IRaceTieJudge>(sp => new RaceTieJudge(
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<DiffCritic>(),
            sp.GetService<ILogger<RaceTieJudge>>()));
        services.AddSingleton(sp => new Scout(
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<WorkerRegistry>(),
            sp.GetRequiredService<IWorkerCatalog>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Scout>>(),
            sp.GetService<IWorkerHealth>(),
            sp.GetService<IBudgetGuard>(),
            sp.GetService<ProcessSlots>()));
        services.AddSingleton<IScout>(sp => sp.GetRequiredService<Scout>());
        services.AddSingleton<ILeadExplorer>(sp => sp.GetRequiredService<Scout>());
        services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<CapatazOptions>>();
            var o = opts.Value;
            var lead = sp.GetRequiredService<ILead>();
            var telemetry = sp.GetRequiredService<RateLimitTelemetry>();
            var gemini = sp.GetService<IGeminiClient>();
            var openRouter = sp.GetService<IOpenRouterClient>();
            var workers = sp.GetService<WorkerRegistry>();
            // The fallback must be the other provider: a Claude lead falls back to Codex and the reverse.
            var fallback = o.Lead.Fallback is { } name && !string.IsNullOrWhiteSpace(name)
                && !string.Equals(name.Trim(), lead.Name, StringComparison.OrdinalIgnoreCase)
                    ? CreateLead(opts, name.Trim(), telemetry, gemini, openRouter, workers)
                    : null;
            var extraLeads = new System.Collections.Concurrent.ConcurrentDictionary<string, ILead?>(StringComparer.OrdinalIgnoreCase);
            return new JobRunner(
                lead,
                sp.GetRequiredService<JobScheduler>(),
                sp.GetRequiredService<IEventStore>(),
                sp.GetRequiredService<IOptions<CapatazOptions>>(),
                sp.GetRequiredService<ILogger<JobRunner>>(),
                sp.GetRequiredService<JobIntegrator>(),
                sp.GetRequiredService<JobVerifier>(),
                sp.GetRequiredService<IRepairEngine>(),
                sp.GetRequiredService<WorktreeManager>(),
                sp.GetRequiredService<DataPaths>(),
                sp.GetService<IBudgetGuard>(),
                fallback,
                sp.GetRequiredService<IJobEscalator>(),
                sp.GetService<IRouteSignals>(),
                sp.GetRequiredService<IWorkerCatalog>(),
                sp.GetRequiredService<IModelPolicy>(),
                sp.GetRequiredService<DirectAnswerer>(),
                sp.GetRequiredService<GitSyncer>(),
                sp.GetRequiredService<IssueReader>(),
                sp.GetService<IDiffCritic>(),
                sp.GetRequiredService<BranchMerger>(),
                sp.GetRequiredService<ProjectStore>(),
                sp.GetService<SharedWorktreePool>(),
                sp.GetRequiredService<TaskEventHub>(),
                sp.GetRequiredService<IRepoMemoryStore>(),
                sp.GetService<IRaceTieJudge>(),
                sp.GetService<CodexAppServerClient>(),
                sp.GetService<ILeadExplorer>(),
                providerName =>
                {
                    if (string.Equals(providerName, lead.Name, StringComparison.OrdinalIgnoreCase))
                        return lead;
                    if (fallback is not null && string.Equals(providerName, fallback.Name, StringComparison.OrdinalIgnoreCase))
                        return fallback;
                    return extraLeads.GetOrAdd(providerName, n => CreateLead(opts, n, telemetry, gemini, openRouter, workers));
                },
                sp.GetService<IWebResearcher>(),
                sp.GetService<IWorkerHealth>(),
                recorder: sp.GetRequiredService<ToolCallRecorder>());
        });
        services.AddSingleton<JobRunnerHost>();
        services.AddSingleton<JobAdmission>();
        services.AddSingleton<Capataz.Core.Jobs.IRouter>(sp => new ClaudeRouter(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Router, sp.GetRequiredService<IWorkerCatalog>(),
            sp.GetService<IBudgetGuard>(), sp.GetService<IRouteSignals>(), sp.GetRequiredService<IModelPolicy>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Dsh.Price,
            sp.GetService<IOllamaClient>(),
            sp.GetService<IGeminiClient>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.OpenRouter.RouterModel,
            sp.GetService<IOpenRouterClient>()));
        services.AddSingleton<JobService>(sp => new JobService(
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<WorktreeManager>(),
            sp.GetRequiredService<WorkerRegistry>(),
            sp.GetRequiredService<IWorkerCatalog>(),
            sp.GetRequiredService<JobRunnerHost>(),
            sp.GetService<IOptions<CapatazOptions>>(),
            sp.GetService<Capataz.Core.Jobs.IRouter>(),
            sp.GetService<RemoteChecker>(),
            sp.GetService<IssueReader>(),
            sp.GetService<IRouteSignals>(),
            sp.GetService<ProjectStore>(),
            sp.GetService<BanditAdvisor>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<JobAdmission>(),
            sp.GetService<IApprovedJobs>(),
            sp.GetService<IWorkspaceStore>(),
            sp.GetService<IThreadMetadataStore>()));
        services.AddSingleton(sp => new AdvisorService(
            sp.GetRequiredService<IEventStore>(), sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetService<IBudgetGuard>(), sp.GetRequiredService<RateLimitTelemetry>()));
        services.AddSingleton<BranchMerger>();
        services.AddSingleton<JobMerger>();
        services.AddSingleton<JobBaseSyncer>();

        // Hosted services start in order, and before the server accepts requests; they stop in reverse order,
        // so running jobs are interrupted (and their tasks cancelled) while the task runner is still alive.
        services.AddHostedService<InitializerHostedService>();
        services.AddHostedService<UsageWarmUpHostedService>();
        services.AddHostedService<TaskRunnerHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<ConcurrencyMonitor>());
        services.AddHostedService<JobRunnerHostedService>();
        services.AddHostedService<WebhookNotifierService>();
        services.AddHostedService<JobSummaryCacheHostedService>();
        services.AddHostedService<RepoMemoryService>();
        services.AddHostedService<WorkspaceInstructionsService>();
        services.AddHostedService<ThreadTitleService>();
        return services;
    }

    /// <summary>
    /// What an ACP agent may read outside its worktree: the logs, the database and the worker health of the data
    /// directory; never the configuration or the remote token.
    /// </summary>
    public static IReadOnlyList<string> ReadableOutside(DataPaths paths) =>
    [
        paths.LogsDirectory,
        paths.DatabasePath,
        paths.DatabasePath + "-wal",
        paths.DatabasePath + "-shm",
        Path.Combine(paths.Root, "health.json"),
    ];

    /// <summary>The Copilot worker when it is enabled and its executable resolves on PATH; otherwise none.</summary>
    public static IEnumerable<IWorker> CopilotWorkers(CopilotOptions o, TimeProvider time) =>
        o.Enabled && !string.IsNullOrWhiteSpace(o.Executable) && Capataz.Core.Processes.ExecutableResolver.Resolve(o.Executable) is not null
            ? [new CopilotWorker(o, time)]
            : [];

    /// <summary>The OpenCode worker when it is enabled and its executable resolves on PATH; otherwise none.</summary>
    public static IEnumerable<IWorker> OpenCodeWorkers(OpenCodeOptions o, TimeProvider time, DataPaths paths) =>
        o.Enabled && !string.IsNullOrWhiteSpace(o.Executable) && Capataz.Core.Processes.ExecutableResolver.Resolve(o.Executable) is not null
            ? [new OpenCodeWorker(o, time, databasePath: paths.OpenCodeDatabase)]
            : [];

    /// <summary>The list the configuration sets under the Capataz section; null when it sets none.</summary>
    /// <summary>The lead for a provider name ("claude", "codex", "dsh", "gemini", "openrouter", or an ACP/Antigravity profile); null for an unknown name.</summary>
    private static ILead? CreateLead(
        IOptions<CapatazOptions> options, string? provider, RateLimitTelemetry? telemetry = null, IGeminiClient? gemini = null,
        IOpenRouterClient? openRouter = null, WorkerRegistry? workers = null)
    {
        var o = options.Value;
        var key = provider?.Trim().ToLowerInvariant();
        if (key is "claude" or "codex" or "dsh" && !WorkerDefaults.IsEnabled(key, o))
            return null;
        if (!string.IsNullOrEmpty(key)
            && (o.Antigravity.Profiles.ContainsKey(key) || o.AcpWorkers.ContainsKey(key))
            && WorkerDefaults.IsEnabled(key, o)
            && workers?.Find(key) is AcpWorker acpWorker)
            return new AcpLead(acpWorker.Name, acpWorker, options);
        return key switch
        {
            "claude" => new ClaudeLead(o.Lead, telemetry),
            "codex" => new CodexLead(new CodexLeadOptions
            {
                Executable = o.CodexExecutable,
                Model = o.Lead.CodexModel,
                TimeoutSeconds = o.Lead.TimeoutSeconds,
                Price = o.CodexPrice,
            }),
            "dsh" => new DshLead(new DshLeadOptions
            {
                Executable = o.Dsh.Executable,
                Model = o.Lead.DshModel,
                TimeoutSeconds = o.Lead.TimeoutSeconds,
                Price = o.Lead.DshPrice,
            }),
            "gemini" => gemini is null ? null : new GeminiLead(gemini, options),
            "openrouter" => openRouter is null ? null : new OpenRouterLead(openRouter, options),
            _ => workers?.Find(provider?.Trim() ?? "") is AcpWorker registeredAcp && WorkerDefaults.IsEnabled(registeredAcp.Name, o)
                ? new AcpLead(registeredAcp.Name, registeredAcp, options)
                : null,
        };
    }
}

internal sealed class InitializerHostedService(CapatazInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The task concurrency decided at startup: the initial limit of the process slots.</summary>
internal sealed record StartupConcurrency(int Value);

/// <summary>Creates the job list cache at startup, so it follows the events from the first one.</summary>
internal sealed class JobSummaryCacheHostedService : IHostedService
{
    public JobSummaryCacheHostedService(JobSummaryCache cache) => ArgumentNullException.ThrowIfNull(cache);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Starts the first reading of the quotas, so the router has it early; it does not hold the startup.</summary>
internal sealed class UsageWarmUpHostedService(ClaudeUsageReader claude, CodexUsageReader codex, AntigravityUsageReader agy) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        claude.Peek();
        codex.Peek();
        agy.Peek();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class JobRunnerHostedService(
    JobRunnerHost host,
    CapatazInitializer initializer,
    JobService jobService,
    IOptions<CapatazOptions> options,
    ILogger<JobRunnerHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var jobId in initializer.DeferredJobIds)
        {
            try
            {
                if (await jobService.ReadmitAsync(jobId, cancellationToken).ConfigureAwait(false))
                    logger.LogInformation("Deferred job {JobId} is waiting for idle quota again", jobId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not put deferred job {JobId} back in the wait", jobId);
            }
        }

        if (!options.Value.AutoResumeInterrupted || initializer.InterruptedJobIds.Count == 0)
            return;

        foreach (var jobId in initializer.InterruptedJobIds)
        {
            try
            {
                var resumed = await jobService.ResumeAsync(jobId, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Auto-resumed interrupted job {JobId}: {Status}", jobId, resumed.Status);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not auto-resume interrupted job {JobId}", jobId);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => host.StopAsync(cancellationToken);
}

internal sealed class TaskRunnerHostedService(TaskRunner runner) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => runner.RunAsync(stoppingToken);
}
