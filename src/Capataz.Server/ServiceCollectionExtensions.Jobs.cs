using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Artifacts;
using Capataz.Core.Kinds;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Stats;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Media;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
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
    /// <summary>Tasks, jobs, routing, verification and repair.</summary>
    private static void AddJobs(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<TaskEventHub>();
        services.AddSingleton<TeamProfileResolver>();
        services.AddSingleton<TeamRoster>();
        services.AddSingleton<MemberPool>();
        services.AddSingleton<TeamMailbox>();
        services.AddSingleton<QualityGateEngine>();
        services.AddSingleton<JobSummaryCache>();
        // The tail must be able to hold what the repair prompts and job.verify.finished report.
        services.AddSingleton(sp => new Verifier(sp.GetRequiredService<WorktreeManager>())
        {
            TailLines = Math.Max(40, sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Repair.OutputTailLines),
            MaxConcurrentRuns = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.MaxConcurrentVerifications,
            WarmPool = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.WarmPool,
            DotnetSharedRestore = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DotnetSharedRestore,
            DotnetSlotArtifacts = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DotnetSlotArtifacts,
            PreVerify = sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Hooks.Enabled
                ? sp.GetRequiredService<HookRunner>().PreVerifyAsync
                : null,
        });
        services.AddSingleton<Capataz.Core.Routing.IRouteSelector, Capataz.Core.Routing.UnifiedRouteSelector>();
        services.AddSingleton<Capataz.Core.Routing.IRouteShadowSink, Capataz.Core.Routing.EventStoreRouteShadowSink>();
        services.AddSingleton<IModelPolicy>(sp => new ModelPolicy(
            store: sp.GetRequiredService<IEventStore>(), options: sp.GetRequiredService<IOptions<CapatazOptions>>(), budget: sp.GetRequiredService<IBudgetGuard>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(), repairStats: sp.GetRequiredService<Capataz.Core.Stats.IRepairStats>(), health: sp.GetRequiredService<IWorkerHealth>(),
            selector: sp.GetRequiredService<Capataz.Core.Routing.IRouteSelector>(), shadowSink: sp.GetRequiredService<Capataz.Core.Routing.IRouteShadowSink>(),
            freeQuota: sp.GetRequiredService<Capataz.Core.Contracts.IFreeQuotaTracker>()));
        services.AddSingleton<TaskQueue>();
        services.AddSingleton(sp => new DependencySync(
            sp.GetRequiredService<IOptions<CapatazOptions>>().Value.DependencySync, sp.GetRequiredService<WorktreeManager>()));
        services.AddSingleton<SharedWorktreePool>();
        services.AddSingleton<TaskOrchestrator>();
        services.AddSingleton<WorkerSteeringRegistry>();
        services.AddSingleton<SubtaskRetryRegistry>();
        services.AddSingleton<SubtaskSteerer>();
        services.AddSingleton<McpApprovalBroker>();
        services.AddSingleton<WorkerQuestionBroker>();
        services.AddSingleton<SubtaskCompileCheck>();
        // The same executable that runs serve also runs mcp: only the last argument changes.
        services.AddSingleton(_ => Client.ServerBootstrap.ServeCommand(
            Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location) is { } serve
                ? new CapatazMcpCommand(serve.Exe, [.. serve.Args.SkipLast(1), "mcp"])
                : new CapatazMcpCommand("", []));
        services.AddSingleton<TaskService>();
        services.AddSingleton<CapatazInitializer>();
        services.AddSingleton(sp =>
        {
            return new TaskRunner(
                queue: sp.GetRequiredService<TaskQueue>(),
                orchestrator: sp.GetRequiredService<TaskOrchestrator>(),
                // As many loops as the ceiling; the current limit is enforced by the process slots.
                maxConcurrency: Math.Max(1, sp.GetRequiredService<IOptions<CapatazOptions>>().Value.MaxConcurrency),
                logger: sp.GetRequiredService<ILogger<TaskRunner>>(),
                slots: sp.GetRequiredService<ProcessSlots>());
        });
        // The stages of a job's kind: the subtask gate, the integration checks and the final render.
        services.AddSingleton<ICommandRunner, ProcessCommandRunner>();
        services.AddSingleton<IStageSource, KindStageSource>();
        services.AddSingleton<IStageRunner, VerifierStageRunner>();
        services.AddSingleton<MediaProbe>();
        services.AddSingleton<ContactSheet>();
        services.AddSingleton<FactualAuditStep>();
        services.AddSingleton<CheckPipeline>();
        services.AddSingleton<IVisualCritic, VisualCritic>();
        services.AddSingleton<ITextCritic, TextCritic>();
        services.AddSingleton<ISubtaskRunner, QueuedSubtaskRunner>();
        services.AddSingleton<IRepairEngine>(sp => new RepairEngine(
            workers: sp.GetRequiredService<WorkerRegistry>(),
            escalation: sp.GetRequiredKeyedService<IWorker>(EscalationWorkerKey),
            worktrees: sp.GetRequiredService<WorktreeManager>(),
            verifier: sp.GetRequiredService<Verifier>(),
            store: sp.GetRequiredService<IEventStore>(),
            paths: sp.GetRequiredService<DataPaths>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            policy: sp.GetRequiredService<IModelPolicy>(),
            clock: sp.GetRequiredService<TimeProvider>(),
            budget: sp.GetRequiredService<IBudgetGuard>(),
            dependencySync: sp.GetRequiredService<DependencySync>(),
            health: sp.GetRequiredService<IWorkerHealth>(),
            slots: sp.GetRequiredService<ProcessSlots>(),
            hub: sp.GetRequiredService<TaskEventHub>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(),
            recorder: sp.GetRequiredService<ToolCallRecorder>(),
            recall: sp.GetRequiredService<MemoryRecall>(),
            jobMcp: sp.GetRequiredService<JobMcp>(),
            workspaces: sp.GetRequiredService<IWorkspaceStore>(),
            kinds: sp.GetRequiredService<IKindRegistry>()));
        services.AddSingleton<JobIntegrator>();
        services.AddSingleton<JobVerifier>(sp => new JobVerifier(
            sp.GetRequiredService<Verifier>(),
            sp.GetRequiredService<WorktreeManager>(),
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<IOptions<CapatazOptions>>(),
            sp.GetRequiredService<DataPaths>(),
            sp.GetRequiredService<IKindRegistry>(),
            sp.GetRequiredService<ArtifactCollector>()));
        services.AddSingleton<WaveVerifier>();
        services.AddSingleton<ContractPreparer>();
        services.AddSingleton<ResourceReservations>();
        services.AddSingleton<JobScheduler>(sp => new JobScheduler(
            runner: sp.GetRequiredService<ISubtaskRunner>(),
            store: sp.GetRequiredService<IEventStore>(),
            repair: sp.GetRequiredService<IRepairEngine>(),
            policy: sp.GetRequiredService<IModelPolicy>(),
            budget: sp.GetRequiredService<IBudgetGuard>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(),
            health: sp.GetRequiredService<IWorkerHealth>(),
            worktrees: sp.GetRequiredService<WorktreeManager>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            reservations: sp.GetRequiredService<IQuotaReservations>(),
            scout: sp.GetRequiredService<IScout>(),
            waveCritic: sp.GetRequiredService<IDiffCritic>(),
            waveVerifier: sp.GetRequiredService<WaveVerifier>(),
            quotaWeights: sp.GetRequiredService<IQuotaWeights>(),
            selector: sp.GetRequiredService<IRouteSelector>(),
            shadowSink: sp.GetRequiredService<IRouteShadowSink>(),
            workspaces: sp.GetRequiredService<IWorkspaceStore>(),
            paths: sp.GetRequiredService<DataPaths>(),
            kinds: sp.GetRequiredService<IKindRegistry>(),
            contract: sp.GetRequiredService<ContractPreparer>(),
            retries: sp.GetRequiredService<SubtaskRetryRegistry>(),
            time: sp.GetRequiredService<TimeProvider>(),
            teams: sp.GetRequiredService<TeamRoster>(),
            members: sp.GetRequiredService<MemberPool>(),
            mailbox: sp.GetRequiredService<TeamMailbox>(),
            gates: sp.GetRequiredService<QualityGateEngine>(),
            resources: sp.GetRequiredService<ResourceReservations>(),
            logger: sp.GetRequiredService<ILogger<JobScheduler>>()));
        // The runner escalates through the service, and the service starts the runner: the lazy handle breaks the cycle.
        services.AddSingleton(sp => new Lazy<JobService>(() => sp.GetRequiredService<JobService>()));
        services.AddSingleton<IJobEscalator, JobEscalator>();
        services.AddSingleton(sp => new McpReachability(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<JobMcp>();
        services.AddSingleton<DirectAnswerer>(sp => new DirectAnswerer(
            store: sp.GetRequiredService<IEventStore>(),
            hub: sp.GetRequiredService<TaskEventHub>(),
            workers: sp.GetRequiredService<WorkerRegistry>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(),
            policy: sp.GetRequiredService<IModelPolicy>(),
            paths: sp.GetRequiredService<DataPaths>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetRequiredService<TimeProvider>(),
            logger: sp.GetRequiredService<ILogger<DirectAnswerer>>(),
            health: sp.GetRequiredService<IWorkerHealth>(),
            budget: sp.GetRequiredService<IBudgetGuard>(),
            pool: sp.GetRequiredService<SharedWorktreePool>(),
            slots: sp.GetRequiredService<ProcessSlots>(),
            workspaces: sp.GetRequiredService<IWorkspaceStore>(),
            recorder: sp.GetRequiredService<ToolCallRecorder>(),
            recall: sp.GetRequiredService<MemoryRecall>(),
            jobMcp: sp.GetRequiredService<JobMcp>()));
        services.AddSingleton<GitSyncer>();
        services.AddSingleton(sp => new DiffCritic(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            logger: sp.GetRequiredService<ILogger<DiffCritic>>(),
            time: sp.GetRequiredService<TimeProvider>(),
            health: sp.GetRequiredService<IWorkerHealth>(),
            budget: sp.GetRequiredService<IBudgetGuard>(),
            slots: sp.GetRequiredService<ProcessSlots>(),
            gemini: sp.GetRequiredService<IGeminiClient>(),
            selector: sp.GetRequiredService<Capataz.Core.Routing.IRouteSelector>(),
            shadowSink: sp.GetRequiredService<Capataz.Core.Routing.IRouteShadowSink>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(),
            completions: sp.GetRequiredService<Capataz.Core.Completions.TextCompletionRegistry>()));
        services.AddSingleton<IDiffCritic>(sp => sp.GetRequiredService<DiffCritic>());
        services.AddSingleton<IRaceTieJudge>(sp => new RaceTieJudge(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            critic: sp.GetRequiredService<DiffCritic>(),
            logger: sp.GetRequiredService<ILogger<RaceTieJudge>>()));
        services.AddSingleton(sp => new Scout(
            store: sp.GetRequiredService<IEventStore>(),
            workers: sp.GetRequiredService<WorkerRegistry>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            time: sp.GetRequiredService<TimeProvider>(),
            logger: sp.GetRequiredService<ILogger<Scout>>(),
            health: sp.GetRequiredService<IWorkerHealth>(),
            budget: sp.GetRequiredService<IBudgetGuard>(),
            slots: sp.GetRequiredService<ProcessSlots>()));
        services.AddSingleton<IScout>(sp => sp.GetRequiredService<Scout>());
        services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<CapatazOptions>>();
            var o = opts.Value;
            var lead = sp.GetRequiredService<ILead>();
            var leads = sp.GetRequiredService<LeadRegistry>();
            // The fallback must be the other provider: a Claude lead falls back to Codex and the reverse.
            var fallback = o.Lead.Fallback is { } name && !string.IsNullOrWhiteSpace(name)
                && !string.Equals(name.Trim(), lead.Name, StringComparison.OrdinalIgnoreCase)
                    ? leads.Get(name)
                    : null;
            return new JobRunner(
                lead: lead,
                teamProfiles: sp.GetRequiredService<TeamProfileResolver>(),
                scheduler: sp.GetRequiredService<JobScheduler>(),
                store: sp.GetRequiredService<IEventStore>(),
                options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
                logger: sp.GetRequiredService<ILogger<JobRunner>>(),
                integrator: sp.GetRequiredService<JobIntegrator>(),
                verifier: sp.GetRequiredService<JobVerifier>(),
                repairEngine: sp.GetRequiredService<IRepairEngine>(),
                worktrees: sp.GetRequiredService<WorktreeManager>(),
                paths: sp.GetRequiredService<DataPaths>(),
                policy: sp.GetRequiredService<IModelPolicy>(),
                budget: sp.GetRequiredService<IBudgetGuard>(),
                fallbackLead: fallback,
                escalator: sp.GetRequiredService<IJobEscalator>(),
                signals: sp.GetRequiredService<IRouteSignals>(),
                catalog: sp.GetRequiredService<IWorkerCatalog>(),
                answerer: sp.GetRequiredService<DirectAnswerer>(),
                gitSyncer: sp.GetRequiredService<GitSyncer>(),
                issueReader: sp.GetRequiredService<IssueReader>(),
                critic: sp.GetRequiredService<IDiffCritic>(),
                merger: sp.GetRequiredService<BranchMerger>(),
                projects: sp.GetRequiredService<ProjectStore>(),
                sharedWorktrees: sp.GetRequiredService<SharedWorktreePool>(),
                hub: sp.GetRequiredService<TaskEventHub>(),
                recall: sp.GetRequiredService<MemoryRecall>(),
                board: sp.GetRequiredService<ProjectBoard>(),
                tieJudge: sp.GetRequiredService<IRaceTieJudge>(),
                codexThreads: sp.GetService<CodexAppServerClient>(),
                explorer: sp.GetRequiredService<ILeadExplorer>(),
                resolveLead: providerName =>
                {
                    if (string.Equals(providerName, lead.Name, StringComparison.OrdinalIgnoreCase))
                        return lead;
                    if (fallback is not null && string.Equals(providerName, fallback.Name, StringComparison.OrdinalIgnoreCase))
                        return fallback;
                    return leads.Get(providerName);
                },
                leadNames: leads.Names,
                webResearcher: sp.GetRequiredService<IWebResearcher>(),
                health: sp.GetRequiredService<IWorkerHealth>(),
                recorder: sp.GetRequiredService<ToolCallRecorder>(),
                behindNotifier: sp.GetRequiredService<RemoteBehindNotifier>(),
                checks: sp.GetRequiredService<CheckPipeline>(),
                probe: sp.GetRequiredService<MediaProbe>(),
                artifacts: sp.GetRequiredService<ArtifactStore>(),
                stageRunner: sp.GetRequiredService<IStageRunner>(),
                workspaces: sp.GetRequiredService<IWorkspaceStore>(),
                visualCritic: sp.GetRequiredService<IVisualCritic>(),
                textCritic: sp.GetRequiredService<ITextCritic>(),
                kinds: sp.GetRequiredService<IKindRegistry>(),
                sheet: sp.GetRequiredService<ContactSheet>(),
                exporter: sp.GetRequiredService<ArtifactExporter>(),
                commands: sp.GetRequiredService<ICommandRunner>(),
                steerer: sp.GetRequiredService<SubtaskSteerer>(),
                time: sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton<RemoteBehindNotifier>();
        services.AddSingleton<JobRunnerHost>();
        services.AddSingleton<JobAdmission>();
        services.AddSingleton<JobChain>();
        services.AddSingleton<ProjectGate>();
        services.AddSingleton<ProjectPauses>();
        services.AddHostedService<ProjectPauseHostedService>();
        services.AddSingleton<Capataz.Core.Jobs.IRouter>(sp => new ClaudeRouter(
            options: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Router, catalog: sp.GetRequiredService<IWorkerCatalog>(),
            policy: sp.GetRequiredService<IModelPolicy>(), budget: sp.GetRequiredService<IBudgetGuard>(), signals: sp.GetRequiredService<IRouteSignals>(),
            gemini: sp.GetRequiredService<IGeminiClient>(),
            completions: sp.GetRequiredService<Capataz.Core.Completions.TextCompletionRegistry>(),
            openRouterModel: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.OpenRouter.RouterModel,
            anthropicModel: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Anthropic.EffectiveTextModel(),
            compatible: name => sp.GetRequiredService<IOptions<CapatazOptions>>().Value.CompatibleProvider(name),
            hedge: sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Hedge,
            isPaid: name => Capataz.Core.Completions.Hedge.IsPaid(name, sp.GetRequiredService<IOptions<CapatazOptions>>().Value)));
        services.AddSingleton<JobService>(sp => new JobService(
            store: sp.GetRequiredService<IEventStore>(),
            worktrees: sp.GetRequiredService<WorktreeManager>(),
            workers: sp.GetRequiredService<WorkerRegistry>(),
            catalog: sp.GetRequiredService<IWorkerCatalog>(),
            host: sp.GetRequiredService<JobRunnerHost>(),
            options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            router: sp.GetRequiredService<Capataz.Core.Jobs.IRouter>(),
            issueReader: sp.GetRequiredService<IssueReader>(),
            signals: sp.GetRequiredService<IRouteSignals>(),
            projects: sp.GetRequiredService<ProjectStore>(),
            bandit: sp.GetRequiredService<BanditAdvisor>(),
            time: sp.GetRequiredService<TimeProvider>(),
            admission: sp.GetRequiredService<JobAdmission>(),
            chain: sp.GetRequiredService<JobChain>(),
            gate: sp.GetRequiredService<ProjectGate>(),
            approvedJobs: sp.GetRequiredService<IApprovedJobs>(),
            workspaces: sp.GetRequiredService<IWorkspaceStore>(),
            threads: sp.GetRequiredService<IThreadMetadataStore>(),
            folders: sp.GetRequiredService<FolderAdoption>(),
            kinds: sp.GetRequiredService<IKindRegistry>()));
        // Folders without git: adopted before the job starts, and given the final files back.
        services.AddSingleton<FolderAdoption>();
        services.AddSingleton<ArtifactExporter>();
        services.AddSingleton(sp => new AdvisorService(
            store: sp.GetRequiredService<IEventStore>(), options: sp.GetRequiredService<IOptions<CapatazOptions>>(),
            budget: sp.GetRequiredService<IBudgetGuard>(), telemetry: sp.GetRequiredService<RateLimitTelemetry>(),
            health: sp.GetRequiredService<IWorkerHealth>(), paths: sp.GetRequiredService<DataPaths>()));
        services.AddSingleton<BranchMerger>();
        services.AddSingleton<JobMerger>();
        services.AddSingleton<JobBaseSyncer>();
    }
}
