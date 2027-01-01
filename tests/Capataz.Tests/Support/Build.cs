using Capataz.Core.Api;
using Capataz.Core.Approvals;
using Capataz.Server;
using Microsoft.EntityFrameworkCore;
using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Budget;
using Capataz.Core.Completions;
using Capataz.Core.Config;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Projects;
using Capataz.Core.Routing;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Tests.Support;

/// <summary>The orchestration classes with what a test does not care about filled in.</summary>
internal static class Build
{
    public static TeamProfileResolver TeamProfileResolver(IOptions<CapatazOptions>? options = null) =>
        new(options ?? Options.Create(new CapatazOptions()));

    public static WorktreeReaper Reaper() => new(Microsoft.Extensions.Logging.Abstractions.NullLogger<WorktreeReaper>.Instance);

    /// <summary>The folders in <paramref name="directory"/>, without the trash of the discarded worktrees.</summary>
    public static IEnumerable<string> WorktreesIn(string directory) =>
        Directory.GetDirectories(directory).Where(d => Path.GetFileName(d) != WorktreeReaper.TrashFolder);

    public static ArtifactStore ArtifactStore(DataPaths paths, IEventStore store, IOptions<CapatazOptions>? options = null) =>
        new(paths, store, options ?? Options.Create(new CapatazOptions()));

    public static ArtifactCollector ArtifactCollector(DataPaths paths, IEventStore store, IOptions<CapatazOptions>? options = null) =>
        new(ArtifactStore(paths, store, options));

    public static ArtifactReaper ArtifactReaper(
        DataPaths paths, IEventStore store, IOptions<CapatazOptions>? options = null, TimeProvider? time = null) =>
        new(ArtifactStore(paths, store, options), store, paths, options ?? Options.Create(new CapatazOptions()), time ?? TimeProvider.System);

    public static ArtifactExporter ArtifactExporter(DataPaths paths, IEventStore store, IOptions<CapatazOptions>? options = null) =>
        new(ArtifactStore(paths, store, options), store, new GitClient());

    public static FolderAdoption FolderAdoption(DataPaths paths, IOptions<CapatazOptions>? options = null)
    {
        var git = new GitClient();
        return new(git, new WorktreeManager(git, Reaper()), paths, options ?? Options.Create(new CapatazOptions()));
    }

    public static JobVerifier JobVerifier(
        WorktreeManager worktrees,
        IEventStore store,
        DataPaths paths,
        IOptions<CapatazOptions>? options = null,
        IKindRegistry? kinds = null,
        ArtifactCollector? collector = null) =>
        new(new Verifier(worktrees), worktrees, store, options ?? Options.Create(new CapatazOptions()), paths,
            kinds ?? new KindRegistry(), collector ?? ArtifactCollector(paths, store, options));

    public static VerifierStageRunner StageRunner(WorktreeManager worktrees, DataPaths paths) =>
        new(new Verifier(worktrees), worktrees, paths);

    public static MediaProbe MediaProbe(IOptions<CapatazOptions>? options = null, ICommandRunner? commands = null) =>
        new(commands ?? new ProcessCommandRunner(), options ?? Options.Create(new CapatazOptions()));

    public static ContactSheet ContactSheet(IOptions<CapatazOptions>? options = null, ICommandRunner? commands = null) =>
        new(commands ?? new ProcessCommandRunner(), options ?? Options.Create(new CapatazOptions()));

    public static CheckPipeline CheckPipeline(
        IEventStore store,
        DataPaths paths,
        WorktreeManager worktrees,
        IOptions<CapatazOptions>? options = null,
        IKindRegistry? kinds = null,
        IStageSource? source = null,
        IStageRunner? runner = null)
    {
        options ??= Options.Create(new CapatazOptions());
        return new(kinds ?? new KindRegistry(), source ?? new KindStageSource(options), runner ?? StageRunner(worktrees, paths),
            ArtifactCollector(paths, store, options), store,
            FactualAudit(store, paths, runner ?? StageRunner(worktrees, paths), options),
            BrowserCheckStep(store, paths, runner ?? StageRunner(worktrees, paths), options), options);
    }

    public static BrowserCheckStep BrowserCheckStep(
        IEventStore store, DataPaths paths, IStageRunner runner, IOptions<CapatazOptions>? options = null)
    {
        options ??= Options.Create(new CapatazOptions());
        return new(new BrowserCheckRunner(options), runner, ArtifactStore(paths, store, options), ContactSheet(options),
            VisualCritic(options), options);
    }

    /// <summary>Without <paramref name="workspaces"/> no job has attachments.</summary>
    public static FactualAuditStep FactualAudit(
        IEventStore store, DataPaths paths, IStageRunner runner, IOptions<CapatazOptions>? options = null, IWorkspaceStore? workspaces = null) =>
        new(runner, store, workspaces!, paths, options ?? Options.Create(new CapatazOptions()));

    /// <summary>Without <paramref name="completions"/> no provider takes images, so no model is ever called.</summary>
    public static VisualCritic VisualCritic(
        IOptions<CapatazOptions>? options = null,
        TextCompletionRegistry? completions = null,
        IWorkerHealth? health = null,
        IBudgetGuard? budget = null) =>
        new(completions ?? new TextCompletionRegistry([]), options ?? Options.Create(new CapatazOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<VisualCritic>.Instance, health!, budget!);

    /// <summary>Without <paramref name="completions"/> there is no provider to ask, so no model is ever called.</summary>
    public static TextCritic TextCritic(
        IOptions<CapatazOptions>? options = null,
        TextCompletionRegistry? completions = null,
        IWorkerHealth? health = null,
        IBudgetGuard? budget = null) =>
        new(completions ?? new TextCompletionRegistry([]), options ?? Options.Create(new CapatazOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TextCritic>.Instance, health!, budget!);

    public static VisualStep VisualStep(
        IEventStore store,
        DataPaths paths,
        WorktreeManager worktrees,
        CheckStep checks,
        IOptions<CapatazOptions>? options = null,
        IVisualCritic? critic = null,
        IKindRegistry? kinds = null,
        ContactSheet? sheet = null,
        IStageRunner? runner = null)
    {
        options ??= Options.Create(new CapatazOptions());
        return new(critic ?? VisualCritic(options), checks, kinds ?? new KindRegistry(), sheet ?? ContactSheet(options),
            ArtifactStore(paths, store, options), runner ?? StageRunner(worktrees, paths), store, options,
            (_, _) => Task.FromResult<IReadOnlyList<WorkspaceAttachment>>([]));
    }

    public static ContractPreparer ContractPreparer(
        WorktreeManager worktrees,
        IEventStore store,
        DataPaths paths,
        ICommandRunner? commands = null,
        IOptions<CapatazOptions>? options = null) =>
        new(worktrees, commands ?? new ProcessCommandRunner(), StageRunner(worktrees, paths), store, paths,
            options ?? Options.Create(new CapatazOptions()));

    public static JobScheduler JobScheduler(
        ISubtaskRunner runner,
        IEventStore store,
        IRepairEngine repair,
        IBudgetGuard? budget = null,
        IModelPolicy? policy = null,
        IWorkerCatalog? catalog = null,
        IWorkerHealth? health = null,
        WorktreeManager? worktrees = null,
        IOptions<CapatazOptions>? options = null,
        IQuotaReservations? reservations = null,
        IScout? scout = null,
        IDiffCritic? waveCritic = null,
        WaveVerifier? waveVerifier = null,
        IQuotaWeights? quotaWeights = null,
        IRouteSelector? selector = null,
        IRouteShadowSink? shadowSink = null,
        IWorkspaceStore? workspaces = null,
        DataPaths? paths = null,
        IKindRegistry? kinds = null,
        ContractPreparer? contract = null,
        TimeProvider? time = null,
        SubtaskRetryRegistry? retries = null,
        TeamRoster? teams = null, MemberPool? members = null, TeamMailbox? mailbox = null,
        ResourceReservations? resources = null) =>
        new(
            runner: runner,
            store: store,
            repair: repair,
            budget: budget!,
            policy: policy ?? ModelPolicy(store, budget: budget!),
            catalog: catalog!,
            health: health!,
            worktrees: worktrees!,
            options: options!,
            reservations: reservations!,
            scout: scout!,
            waveCritic: waveCritic!,
            waveVerifier: waveVerifier!,
            quotaWeights: quotaWeights!,
            selector: selector!,
            shadowSink: shadowSink!,
            workspaces: workspaces!,
            paths: paths!,
            kinds: kinds ?? new KindRegistry(),
            contract: contract ?? ContractPreparer(worktrees ?? new WorktreeManager(new GitClient(), Reaper()), store, paths!),
            retries: retries ?? new SubtaskRetryRegistry(),
            time: time ?? TimeProvider.System,
            teams: teams ?? new TeamRoster(store, options ?? Options.Create(new CapatazOptions()), time ?? TimeProvider.System),
            members: members ?? new MemberPool(store, time ?? TimeProvider.System),
            mailbox: mailbox ?? TeamMailbox(store, paths!, options, time, catalog),
            gates: new QualityGateEngine(options ?? Options.Create(new CapatazOptions())),
            resources: resources ?? new ResourceReservations(time ?? TimeProvider.System),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<JobScheduler>.Instance);

    public static TeamMailbox TeamMailbox(IEventStore store, DataPaths paths, IOptions<CapatazOptions>? options = null,
        TimeProvider? time = null, IWorkerCatalog? catalog = null, TeamRoster? roster = null, MemberPool? pool = null) =>
        new(store, paths, roster ?? new TeamRoster(store, options ?? Options.Create(new CapatazOptions()), time ?? TimeProvider.System),
            pool ?? new MemberPool(store, time ?? TimeProvider.System),
            new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), catalog!, time ?? TimeProvider.System),
            options ?? Options.Create(new CapatazOptions()), time ?? TimeProvider.System);

    public static JobRunner JobRunner(
        ILead lead,
        JobScheduler scheduler,
        IEventStore store,
        IOptions<CapatazOptions> options,
        ILogger<JobRunner> logger,
        JobIntegrator integrator,
        JobVerifier verifier,
        IRepairEngine repairEngine,
        WorktreeManager worktrees,
        DataPaths paths,
        IBudgetGuard? budget = null,
        ILead? fallbackLead = null,
        IJobEscalator? escalator = null,
        IRouteSignals? signals = null,
        IWorkerCatalog? catalog = null,
        IModelPolicy? policy = null,
        DirectAnswerer? answerer = null,
        GitSyncer? gitSyncer = null,
        IssueReader? issueReader = null,
        IDiffCritic? critic = null,
        BranchMerger? merger = null,
        ProjectStore? projects = null,
        SharedWorktreePool? sharedWorktrees = null,
        TaskEventHub? hub = null,
        IRepoMemoryStore? memory = null,
        IRaceTieJudge? tieJudge = null,
        CodexAppServerClient? codexThreads = null,
        ILeadExplorer? explorer = null,
        Func<string, ILead?>? resolveLead = null,
        IWebResearcher? webResearcher = null,
        IWorkerHealth? health = null,
        ToolCallRecorder? recorder = null,
        IMemorySearch? memorySearch = null,
        IEpisodeStore? episodes = null,
        IWorkspaceStore? workspaces = null,
        RemoteBehindNotifier? behindNotifier = null,
        CheckPipeline? checks = null,
        MediaProbe? probe = null,
        ArtifactStore? artifacts = null,
        IStageRunner? stageRunner = null,
        IVisualCritic? visualCritic = null,
        ITextCritic? textCritic = null,
        IKindRegistry? kinds = null,
        ContactSheet? sheet = null,
        ArtifactExporter? exporter = null,
        ICommandRunner? commands = null,
        IReadOnlyList<string>? leadNames = null,
        TimeProvider? time = null) =>
        new(
            lead: lead,
            teamProfiles: TeamProfileResolver(options),
            scheduler: scheduler,
            store: store,
            options: options,
            logger: logger,
            integrator: integrator,
            verifier: verifier,
            repairEngine: repairEngine,
            worktrees: worktrees,
            paths: paths,
            budget: budget!,
            fallbackLead: fallbackLead!,
            escalator: escalator!,
            signals: signals!,
            catalog: catalog!,
            policy: policy ?? ModelPolicy(store, options, budget, catalog),
            answerer: answerer!,
            gitSyncer: gitSyncer!,
            issueReader: issueReader!,
            critic: critic!,
            merger: merger!,
            projects: projects!,
            sharedWorktrees: sharedWorktrees!,
            hub: hub!,
            recall: MemoryRecall(store, options, memory, memorySearch, episodes, workspaces),
            board: ProjectBoard(store, options, workspaces),
            tieJudge: tieJudge!,
            workspaces: workspaces!,
            codexThreads: codexThreads,
            explorer: explorer!,
            resolveLead: resolveLead,
            webResearcher: webResearcher!,
            health: health!,
            recorder: recorder!,
            behindNotifier: behindNotifier!,
            checks: checks ?? CheckPipeline(store, paths, worktrees, options, runner: stageRunner),
            probe: probe ?? MediaProbe(options),
            artifacts: artifacts ?? ArtifactStore(paths, store, options),
            stageRunner: stageRunner ?? StageRunner(worktrees, paths),
            visualCritic: visualCritic ?? VisualCritic(options),
            textCritic: textCritic ?? TextCritic(options),
            kinds: kinds ?? new KindRegistry(),
            sheet: sheet ?? ContactSheet(options),
            exporter: exporter ?? ArtifactExporter(paths, store, options),
            commands: commands ?? new ProcessCommandRunner(),
            steerer: new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), catalog!, TimeProvider.System),
            time: time ?? TimeProvider.System,
            leadNames: leadNames);

    public static RepairEngine RepairEngine(
        WorkerRegistry workers,
        IWorker escalation,
        WorktreeManager worktrees,
        Verifier verifier,
        IEventStore store,
        DataPaths paths,
        IOptions<CapatazOptions> options,
        TimeProvider? clock = null,
        IBudgetGuard? budget = null,
        DependencySync? dependencySync = null,
        IModelPolicy? policy = null,
        IWorkerHealth? health = null,
        ProcessSlots? slots = null,
        TaskEventHub? hub = null,
        IWorkerCatalog? catalog = null,
        ToolCallRecorder? recorder = null,
        MemoryRecall? recall = null,
        IWorkspaceStore? workspaces = null) =>
        new(
            workers: workers,
            escalation: escalation,
            worktrees: worktrees,
            verifier: verifier,
            store: store,
            paths: paths,
            options: options,
            clock: clock!,
            budget: budget!,
            dependencySync: dependencySync!,
            policy: policy ?? ModelPolicy(store, options, budget),
            health: health!,
            slots: slots!,
            hub: hub!,
            catalog: catalog!,
            recorder: recorder!,
            recall: recall ?? MemoryRecall(store, options),
            jobMcp: JobMcp(store, options),
            workspaces: workspaces!,
            kinds: new KindRegistry());

    /// <summary>
    /// The memory recall of a test: over <paramref name="memory"/> and <paramref name="search"/> when given; without a
    /// search nothing is found, so nothing is recalled or recorded.
    /// </summary>
    public static MemoryRecall MemoryRecall(
        IEventStore store,
        IOptions<CapatazOptions> options,
        IRepoMemoryStore? memory = null,
        IMemorySearch? search = null,
        IEpisodeStore? episodes = null,
        IWorkspaceStore? workspaces = null,
        TimeProvider? time = null) =>
        new(
            store: memory ?? NothingStored.Instance,
            search: search ?? NothingStored.Instance,
            episodes: episodes ?? NothingStored.Instance,
            workspaces: workspaces!,
            events: store,
            options: options,
            time: time ?? TimeProvider.System,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<MemoryRecall>.Instance);

    public static ProjectBoard ProjectBoard(
        IEventStore store, IOptions<CapatazOptions> options, IWorkspaceStore? workspaces = null, TimeProvider? time = null) =>
        new(store, workspaces!, options, time ?? TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectBoard>.Instance);

    /// <summary>A memory with nothing in it: no lesson, no search result, no episode.</summary>
    private sealed class NothingStored : IRepoMemoryStore, IMemorySearch, IEpisodeStore
    {
        public static readonly NothingStored Instance = new();

        public Task AddAsync(RepoMemoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepoMemoryItem>>([]);

        public Task<IReadOnlyList<Capataz.Core.Contracts.RetrievalResult>> SearchAsync(
            MemorySearchRequest request, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Capataz.Core.Contracts.RetrievalResult>>([]);

        public Task UpsertAsync(JobEpisode episode, CancellationToken ct) => Task.CompletedTask;

        public Task<JobEpisode?> GetAsync(string jobId, CancellationToken ct) => Task.FromResult<JobEpisode?>(null);

        public Task<IReadOnlySet<string>> KnownJobIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    public static ClaudeRouter ClaudeRouter(
        RouterOptions options,
        IWorkerCatalog catalog,
        IBudgetGuard? budget = null,
        IRouteSignals? signals = null,
        IModelPolicy? policy = null,
        ModelPrice? dshPrice = null,
        IOllamaClient? ollama = null,
        IGeminiClient? gemini = null,
        string? openRouterModel = null,
        IOpenRouterClient? openRouter = null,
        IEnumerable<ITextCompletion>? extra = null,
        CapatazOptions? capataz = null) =>
        new(
            options: options,
            catalog: catalog,
            budget: budget!,
            signals: signals!,
            policy: policy ?? ModelPolicy(budget: budget!, catalog: catalog),
            gemini: gemini!,
            completions: Completions(new CapatazOptions(), dshPrice: dshPrice, ollama: ollama, gemini: gemini, openRouter: openRouter, extra: extra),
            openRouterModel: openRouterModel,
            compatible: capataz is null ? null : capataz.CompatibleProvider);

    /// <summary>The completion providers of a test: the CLIs by their configured executables, the clients that were given.</summary>
    public static TextCompletionRegistry Completions(
        CapatazOptions options,
        TimeProvider? time = null,
        CodexAppServerClient? appServer = null,
        ModelPrice? dshPrice = null,
        IOllamaClient? ollama = null,
        IGeminiClient? gemini = null,
        IOpenRouterClient? openRouter = null,
        WorkerRegistry? workers = null,
        IEnumerable<ITextCompletion>? extra = null)
    {
        time ??= TimeProvider.System;
        List<ITextCompletion> providers =
        [
            new ClaudeCompletion(options.Lead.Executable),
            new CodexCompletion(options.CodexExecutable, options.CodexPrice, time, appServer),
            new DshCompletion(options.Dsh.Executable, dshPrice, time),
        ];
        if (ollama is not null) providers.Add(new OllamaCompletion(ollama));
        if (gemini is not null) providers.Add(new GeminiCompletion(gemini));
        if (openRouter is not null) providers.Add(new OpenRouterCompletion(openRouter));
        if (workers is not null)
            providers.AddRange(workers.Names.Select(workers.Find).OfType<AcpWorker>().Select(w => new AcpCompletion(w)));
        if (extra is not null) providers.AddRange(extra);
        return new TextCompletionRegistry(providers);
    }

    public static AcpProcessPool AcpProcessPool(
        TimeProvider? time = null) =>
        new(
            time: time!);

    public static AdvisorReportService AdvisorReportService(
        IEventStore store,
        IOptions<CapatazOptions> options,
        IArmStatsSource? arms = null,
        ITaskEmbedder? embedder = null) =>
        new(
            store: store,
            options: options,
            arms: arms!,
            embedder: embedder!);

    public static AdvisorService AdvisorService(
        IEventStore store,
        IOptions<CapatazOptions> options,
        IBudgetGuard? budget = null,
        RateLimitTelemetry? telemetry = null,
        IWorkerHealth? health = null,
        DataPaths? paths = null) =>
        new(
            store: store,
            options: options,
            budget: budget!,
            telemetry: telemetry!,
            health: health ?? WorkerHealthTracker(options),
            paths: paths!);

    public static BanditAdvisor BanditAdvisor(
        IArmStatsSource source,
        IOptions<CapatazOptions> options,
        TimeProvider time,
        Capataz.Core.Budget.ILambdaPacer? pacer = null,
        IDuelSource? duels = null,
        ITaskEmbedder? embedder = null) =>
        new(
            source: source,
            options: options,
            time: time,
            pacer: pacer!,
            duels: duels!,
            embedder: embedder!);

    public static BudgetGuard BudgetGuard(
        IEventStore store,
        IOptions<CapatazOptions> options,
        TimeProvider time,
        IQuotaReservations? reservations = null,
        RateLimitTelemetry? telemetry = null,
        IQuotaWeights? quotaWeights = null,
        IUsageSource? claudeUsage = null) =>
        new(
            store: store,
            options: options,
            time: time,
            reservations: reservations!,
            telemetry: telemetry!,
            quotaWeights: quotaWeights!,
            claudeUsage: claudeUsage);

    public static ClaudeLead ClaudeLead(
        LeadOptions options,
        RateLimitTelemetry? telemetry = null) =>
        new(
            options: options,
            telemetry: telemetry!);

    public static ClaudeUsageReader ClaudeUsageReader(
        Func<CancellationToken, Task<string>> fetch,
        TimeProvider time,
        RateLimitTelemetry? telemetry = null,
        Func<CancellationToken, Task<bool?>>? loggedIn = null) =>
        new(
            fetch: fetch,
            time: time,
            telemetry: telemetry!,
            loggedIn: loggedIn ?? (_ => Task.FromResult<bool?>(null)));

    public static ClaudeWorker ClaudeWorker(
        ClaudeWorkerOptions options,
        RateLimitTelemetry? telemetry = null,
        ClaudeLiveSessions? live = null) =>
        new(
            options: options,
            telemetry: telemetry!,
            live: live ?? new ClaudeLiveSessions(TimeProvider.System));

    public static CodexWorker CodexWorker(
        CodexWorkerOptions options,
        TimeProvider? timeProvider = null,
        CodexAppServerClient? appServer = null) =>
        new(
            options: options,
            timeProvider: timeProvider!,
            appServer: appServer);

    public static DiffCritic DiffCritic(
        IOptions<CapatazOptions> options,
        ILogger<DiffCritic>? logger = null,
        TimeProvider? time = null,
        IWorkerHealth? health = null,
        IBudgetGuard? budget = null,
        ProcessSlots? slots = null,
        CodexAppServerClient? appServer = null,
        IOllamaClient? ollama = null,
        IGeminiClient? gemini = null,
        IOpenRouterClient? openRouter = null,
        IRouteSelector? selector = null,
        IRouteShadowSink? shadowSink = null,
        IWorkerCatalog? catalog = null,
        WorkerRegistry? workers = null,
        TextCompletionRegistry? completions = null) =>
        new(
            options: options,
            logger: logger!,
            time: time!,
            health: health!,
            budget: budget!,
            slots: slots!,
            gemini: gemini!,
            selector: selector!,
            shadowSink: shadowSink!,
            catalog: catalog!,
            completions: completions ?? Completions(options.Value, time, appServer, options.Value.Dsh.Price, ollama, gemini, openRouter, workers));

    public static DshWorker DshWorker(
        DshOptions options,
        TimeProvider? time = null,
        IWorkerBalance? balance = null) =>
        new(
            options: options,
            time: time!,
            balance: balance!);

    public static FreeQuotaTracker FreeQuotaTracker(
        IOptions<CapatazOptions> options,
        IEventStore? store = null,
        TimeProvider? time = null) =>
        new(
            options: options,
            store: store!,
            time: time!);

    public static GeminiClient GeminiClient(
        IOptions<CapatazOptions> options,
        HttpClient? http = null,
        TimeProvider? time = null,
        Func<string, string?>? environment = null,
        IFreeQuotaTracker? freeQuota = null) =>
        new(
            options: options,
            http: http,
            time: time!,
            environment: environment,
            freeQuota: freeQuota!);

    public static JobBaseSyncer JobBaseSyncer(
        IEventStore store,
        WorktreeManager worktrees,
        JobVerifier verifier,
        IRepairEngine repair,
        DataPaths paths,
        IOptions<CapatazOptions> options,
        Verifier? rawVerifier = null,
        TaskEventHub? hub = null,
        TimeProvider? time = null,
        ILogger<JobBaseSyncer>? log = null,
        IKindRegistry? kinds = null) =>
        new(
            store: store,
            worktrees: worktrees,
            verifier: verifier,
            repair: repair,
            paths: paths,
            options: options,
            rawVerifier: rawVerifier!,
            hub: hub!,
            kinds: kinds ?? new KindRegistry(),
            time: time!,
            log: log!);

    public static JobSummaryCache JobSummaryCache(
        IEventStore store,
        TaskEventHub hub,
        TimeProvider? time = null) =>
        new(
            store: store,
            hub: hub,
            time: time!);

    public static ModelPolicy ModelPolicy(
        IEventStore? store = null,
        IOptions<CapatazOptions>? options = null,
        IBudgetGuard? budget = null,
        IWorkerCatalog? catalog = null,
        Capataz.Core.Stats.IRepairStats? repairStats = null,
        IWorkerHealth? health = null,
        IRouteSelector? selector = null,
        IRouteShadowSink? shadowSink = null) =>
        new(
            store: store!,
            options: options!,
            budget: budget!,
            catalog: catalog!,
            repairStats: repairStats!,
            health: health!,
            selector: selector!,
            shadowSink: shadowSink!, freeQuota: null!);

    public static OllamaClient OllamaClient(
        IOptions<CapatazOptions> options,
        HttpClient? http = null,
        TimeProvider? time = null) =>
        new(
            options: options,
            http: http,
            time: time!);

    public static OpenRouterClient OpenRouterClient(
        IOptions<CapatazOptions> options,
        HttpClient? http = null,
        TimeProvider? time = null,
        Func<string, string?>? environment = null,
        IFreeQuotaTracker? freeQuota = null) =>
        new(
            options: options,
            http: http,
            time: time!,
            environment: environment,
            freeQuota: freeQuota!);

    public static QuotaWeightsService QuotaWeightsService(
        IEventStore store,
        IOptions<CapatazOptions> options,
        TimeProvider? time = null) =>
        new(
            store: store,
            options: options,
            time: time!);

    public static RaceTieJudge RaceTieJudge(
        IOptions<CapatazOptions> options,
        ReadOnlyJsonRunner run,
        ILogger<RaceTieJudge>? logger = null) =>
        new(
            options: options,
            run: run,
            logger: logger!);

    public static RepoMemoryConsolidator RepoMemoryConsolidator(
        IEventStore store,
        IRepoMemoryStore memory,
        IOptions<CapatazOptions> options,
        TimeProvider time,
        IOllamaClient? ollama = null,
        IOpenRouterClient? openRouter = null) =>
        new(
            store: store,
            memory: memory,
            options: options,
            time: time,
            completions: Completions(options.Value, time, ollama: ollama, openRouter: openRouter));

    public static RouteSignalsProvider RouteSignalsProvider(
        IReadOnlyDictionary<string, IUsageSource> sources,
        IWorkerHistory history,
        CapatazOptions options,
        QuotaLog? quotaLog = null,
        TimeProvider? time = null,
        IQuotaReservations? reservations = null,
        ILogger<RouteSignalsProvider>? logger = null,
        IFreeQuotaTracker? freeQuota = null) =>
        new(
            sources: sources,
            history: history,
            options: options,
            quotaLog: quotaLog,
            time: time!,
            reservations: reservations!,
            logger: logger!,
            freeQuota: freeQuota!);

    public static Scout Scout(
        IEventStore store,
        WorkerRegistry workers,
        IWorkerCatalog catalog,
        IOptions<CapatazOptions> options,
        TimeProvider time,
        ILogger<Scout> logger,
        IWorkerHealth? health = null,
        IBudgetGuard? budget = null,
        ProcessSlots? slots = null) =>
        new(
            store: store,
            workers: workers,
            catalog: catalog,
            options: options,
            time: time,
            logger: logger,
            health: health!,
            budget: budget!,
            slots: slots!);

    public static SharedWorktreePool SharedWorktreePool(
        GitClient git,
        WorktreeManager worktrees,
        DataPaths paths,
        IOptions<CapatazOptions>? options = null) =>
        new(
            git: git,
            worktrees: worktrees,
            paths: paths,
            options: options!);

    public static SqliteThreadMetadataStore SqliteThreadMetadataStore(
        IDbContextFactory<CapatazDbContext> factory,
        TimeProvider? time = null) =>
        new(
            factory: factory,
            time: time!);

    public static SqliteWorkspaceStore SqliteWorkspaceStore(
        IDbContextFactory<CapatazDbContext> factory,
        TimeProvider? time = null) =>
        new(
            factory: factory,
            time: time!);

    public static TaskOrchestrator TaskOrchestrator(
        IEventStore store,
        TaskEventHub hub,
        WorkerRegistry workers,
        WorktreeManager worktrees,
        Verifier verifier,
        DataPaths paths,
        TimeProvider time,
        ILogger<TaskOrchestrator> logger,
        DependencySync? dependencySync = null,
        SharedWorktreePool? sharedWorktrees = null,
        IWorkerHealth? health = null,
        IOptions<CapatazOptions>? options = null,
        WorkerSteeringRegistry? steeringRegistry = null,
        ToolCallRecorder? recorder = null,
        JobMcp? jobMcp = null,
        IWorkspaceStore? workspaces = null,
        WorkerQuestionBroker? questions = null,
        SubtaskRetryRegistry? retries = null) =>
        new(
            store: store,
            hub: hub,
            workers: workers,
            worktrees: worktrees,
            verifier: verifier,
            paths: paths,
            time: time,
            logger: logger,
            dependencySync: dependencySync!,
            sharedWorktrees: sharedWorktrees!,
            health: health!,
            options: options ?? Options.Create(new CapatazOptions()),
            steeringRegistry: steeringRegistry!,
            recorder: recorder!,
            jobMcp: jobMcp ?? JobMcp(store, options),
            approvals: new McpApprovalBroker(store, time),
            workspaces: workspaces!,
            questions: questions ?? new WorkerQuestionBroker(store, options ?? Options.Create(new CapatazOptions()), time),
            retries: retries ?? new SubtaskRetryRegistry());

    /// <summary>The tools of a job: without a workspace store and a catalog, enough for jobs whose kind lists no server.</summary>
    public static JobMcp JobMcp(
        IEventStore store, IOptions<CapatazOptions>? options = null, IWorkspaceStore? workspaces = null,
        IWorkerCatalog? catalog = null) =>
        new(store, options ?? Options.Create(new CapatazOptions()), workspaces!, catalog!,
            new McpReachability(TimeProvider.System, (_, _, _) => Task.FromResult(true)),
            new CapatazMcpCommand("capataz", ["mcp"]),
            new TeamRoster(store, options ?? Options.Create(new CapatazOptions()), TimeProvider.System));

    public static TaskRunner TaskRunner(
        TaskQueue queue,
        TaskOrchestrator orchestrator,
        int maxConcurrency,
        ILogger<TaskRunner> logger,
        ProcessSlots? slots = null) =>
        new(
            queue: queue,
            orchestrator: orchestrator,
            maxConcurrency: maxConcurrency,
            logger: logger,
            slots: slots!);

    public static TaskService TaskService(
        IEventStore store,
        TaskQueue queue,
        WorkerRegistry workers,
        WorktreeManager worktrees,
        IBudgetGuard? budget = null,
        IOptions<CapatazOptions>? options = null) =>
        new(
            store: store,
            queue: queue,
            workers: workers,
            worktrees: worktrees,
            budget: budget!,
            options: options!);

    public static ThreadTitleGenerator ThreadTitleGenerator(
        IOptions<CapatazOptions> options,
        IOllamaClient? ollama = null,
        IOpenRouterClient? openRouter = null) =>
        new(
            options: options,
            completions: Completions(options.Value, ollama: ollama, openRouter: openRouter));

    public static ToolCallRecorder ToolCallRecorder(
        DataPaths paths,
        TimeProvider time,
        ILogger<ToolCallRecorder> logger,
        TaskEventHub? hub = null) =>
        new(
            paths: paths,
            time: time,
            logger: logger,
            hub: hub!);

    public static UnifiedRouteSelector UnifiedRouteSelector(
        IWorkerCatalog catalog,
        IOptions<CapatazOptions> options,
        IRouteSignals? signals = null,
        IQuotaReservations? reservations = null,
        IWorkerHealth? health = null,
        TimeProvider? time = null,
        IBudgetGuard? budget = null) =>
        new(
            catalog: catalog,
            options: options,
            signals: signals!,
            reservations: reservations!,
            health: health!,
            time: time!,
            budget: budget!);

    public static WorkerCatalog WorkerCatalog(
        WorkerRegistry registry,
        IOptions<CapatazOptions> options,
        IRouteSignals? signals = null,
        IBudgetGuard? budget = null,
        IWorkerHealth? health = null,
        IWorkerBalance? balance = null,
        Func<string, string?>? env = null) =>
        new(
            registry: registry,
            options: options,
            signals: signals!,
            budget: budget!,
            health: health!,
            balance: balance!,
            env: env);

    public static OpenRouterGateway OpenRouterGateway(
        IFreeQuotaTracker quota, TimeProvider time, HttpClient? http = null, IModelQuarantine? quarantine = null,
        Action<OpenRouterOptions>? configure = null)
    {
        var options = new OpenRouterOptions { BaseUrl = "https://upstream.test/api/v1" };
        configure?.Invoke(options);
        return new(quota, time, options, quarantine ?? new FileModelQuarantine(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n"))), http);
    }

    public static WorkerHealthTracker WorkerHealthTracker(
        IOptions<CapatazOptions>? options = null,
        TimeProvider? time = null,
        IHealthStore? store = null,
        RateLimitTelemetry? telemetry = null) =>
        new(
            options: options!,
            time: time!,
            store: store!,
            telemetry: telemetry!);

    public static WorkspaceInstructionsSynthesizer WorkspaceInstructionsSynthesizer(
        IWorkspaceStore workspaces,
        IEventStore store,
        IRepoMemoryStore? memory,
        IOptions<CapatazOptions> options,
        TimeProvider time,
        IOllamaClient? ollama = null,
        IOpenRouterClient? openRouter = null,
        IGeminiClient? gemini = null) =>
        new(
            workspaces: workspaces,
            store: store,
            memory: memory,
            options: options,
            time: time,
            completions: Completions(options.Value, ollama: ollama, gemini: gemini, openRouter: openRouter));

    public static RouteSignalsProvider RouteSignalsProvider(IUsageSource claude, IUsageSource codex, IWorkerHistory history) =>
        RouteSignalsProvider(new Dictionary<string, IUsageSource> { ["claude"] = claude, ["codex"] = codex }, history, new CapatazOptions());

    public static UsageCatalog UsageCatalog(
        CapatazOptions options, IWorkerCatalog workers,
        IUsageSource claude, IUsageSource codex, IUsageSource antigravity,
        IFreeQuotaTracker freeQuota, IBudgetGuard budget, UsageMeters meters,
        Func<CancellationToken, Task<KeySpendDto?>> openRouterKey,
        Func<CancellationToken, Task<IReadOnlyList<UsageAmount>?>> deepSeekAmounts,
        TimeProvider time, Func<string, string?>? environment = null, QuotaHistory? history = null) =>
        new(options, workers, claude, codex, antigravity, freeQuota, budget, meters, openRouterKey, deepSeekAmounts,
            time, history!, new AnthropicSpend(() => options.Anthropic.MonthlyLimitUsd, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), time), environment);

    public static DeepSeekBalance DeepSeekBalance(DshOptions options, HttpClient? http = null, TimeProvider? time = null,
        Func<string, string?>? environment = null) =>
        new(options, time!, http, environment);

    public static ConcurrencyMonitor ConcurrencyMonitor(
        ProcessSlots slots, IOptions<CapatazOptions> options, ILogger<ConcurrencyMonitor> logger,
        TimeProvider? time = null, Func<long?>? availableMemory = null) =>
        new(slots, options, logger, time!, availableMemory);
}
