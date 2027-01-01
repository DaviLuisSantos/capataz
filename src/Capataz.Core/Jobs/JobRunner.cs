using Capataz.Core.Artifacts;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Projects;
using Capataz.Core.Streaming;
using Capataz.Core.Telemetry;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Drives one job: asks the lead for a plan (up to two attempts), validates it, runs it, integrates the subtask branches,
/// verifies the integration (repairing it when needed) and writes the terminal event. A question job only runs the
/// plan: its branches are deleted and nothing is integrated, verified, repaired or escalated. A job whose subtasks all
/// succeeded without changing any file is not integrated or verified either. A question whose worker answers in place
/// skips the plan, the scheduler and the worktrees (see <see cref="DirectAnswerer"/>).
/// </summary>
public sealed class JobRunner
{
    public const int MaxPlanAttempts = 2;
    public const string ShutdownReason = "interrupted (server shutting down)";
    public const string CancelledReason = "cancelled";
    public const string NeedsHuman = "needs_human";

    /// <summary>
    /// Reason of a job whose integration failed at the dependency install exactly as the base commit does (the base is
    /// broken, not the diff). Shown translated by the web; do not reword.
    /// </summary>
    public const string BaseInstallFailed = "the base commit already fails the dependency install";

    /// <summary>
    /// Reason of a job whose integration failed only tests that the base commit fails too (the base is broken, not the
    /// diff). Shown translated by the web; do not reword.
    /// </summary>
    public const string BaseTestsFail = "the same tests already fail at the base commit";

    /// <summary>Failure kind of a job stopped before the lead because its test or build command names a program that cannot be found.</summary>
    public const string CommandNotFound = "test_command_not_found";

    /// <summary>Failure kind of a job stopped before any worker because its plan makes a voice this machine cannot make.</summary>
    public const string VoiceMissing = "narration_voice_missing";

    /// <summary>The subtask id the live stream gives to the lead's output.</summary>
    public const string LeadSubtaskId = "lead";

    private readonly JobScheduler scheduler;
    private readonly IKindRegistry kinds;
    private readonly IEventStore store;
    private readonly IOptions<CapatazOptions> options;
    private readonly ILogger<JobRunner> logger;
    private readonly TimeProvider callTime;
    private readonly DataPaths callPaths;
    private readonly WorktreeManager worktrees;
    private readonly DirectAnswerer answerer;
    private readonly GitSyncer gitSyncer;
    private readonly RemoteBehindNotifier behindNotifier;
    private readonly CodexAppServerClient? codexThreads;
    private readonly JobEventLog eventLog;
    private readonly JobEnder ender;
    private readonly CitedIssues issues;
    private readonly LeadPreparation preparation;
    private readonly JobPlanner planner;
    private readonly AmendmentWriter amendments;
    private readonly JobFinisher finisher;
    private readonly RaceFinisher raceFinisher;
    private readonly IStageRunner stageRunner;
    private readonly ICommandRunner commands;
    private readonly TeamProfileResolver teamProfiles;

    public JobRunner(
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
        IModelPolicy policy,
        IBudgetGuard budget,
        ILead fallbackLead,
        IJobEscalator escalator,
        IRouteSignals signals,
        IWorkerCatalog catalog,
        DirectAnswerer answerer,
        GitSyncer gitSyncer,
        IssueReader issueReader,
        IDiffCritic critic,
        BranchMerger merger,
        ProjectStore projects,
        SharedWorktreePool sharedWorktrees,
        TaskEventHub hub,
        MemoryRecall recall,
        ProjectBoard board,
        IRaceTieJudge tieJudge,
        ILeadExplorer explorer,
        IWebResearcher webResearcher,
        IWorkerHealth health,
        ToolCallRecorder recorder,
        RemoteBehindNotifier behindNotifier,
        CheckPipeline checks,
        MediaProbe probe,
        ArtifactStore artifacts,
        IStageRunner stageRunner,
        IWorkspaceStore workspaces,
        IVisualCritic visualCritic,
        ITextCritic textCritic,
        IKindRegistry kinds,
        ContactSheet sheet,
        ArtifactExporter exporter,
        ICommandRunner commands,
        SubtaskSteerer steerer,
        TeamProfileResolver teamProfiles,
        TimeProvider time,
        CodexAppServerClient? codexThreads = null,
        Func<string, ILead?>? resolveLead = null,
        IReadOnlyList<string>? leadNames = null)
    {
        callTime = time;
        callPaths = paths;
        this.scheduler = scheduler;
        this.kinds = kinds;
        this.store = store;
        this.options = options;
        this.logger = logger;
        this.worktrees = worktrees;
        this.answerer = answerer;
        this.gitSyncer = gitSyncer;
        this.behindNotifier = behindNotifier;
        this.codexThreads = codexThreads;
        this.stageRunner = stageRunner;
        this.commands = commands;
        this.teamProfiles = teamProfiles;

        Task<IReadOnlyList<WorkspaceAttachment>> AttachmentsAsync(JobCreated job, CancellationToken ct) =>
            WorkspaceAttachments.ListAsync(workspaces, paths, job.WorkspaceId, ct, job.Kind, job.RepoPath, job.BaseCommit, logger);

        eventLog = new JobEventLog(store);
        ender = new JobEnder(eventLog, worktrees, options, escalator, logger);
        issues = new CitedIssues(issueReader);
        preparation = new LeadPreparation(recall, board, explorer, webResearcher, verifier, catalog, options, logger);

        var early = new EarlySubtasks(eventLog, scheduler, issues, worktrees, options, logger);
        var swarm = new SwarmPlanner(signals, options, logger);
        var selector = new LeadSelector(lead, fallbackLead, resolveLead, leadNames, policy, budget, health, options);
        var workerList = new LeadWorkerList(signals, catalog, options, logger);
        var checkouts = new LeadCheckouts(sharedWorktrees, worktrees, paths, logger, AttachmentsAsync);
        var caller = new LeadCaller(early, hub, recorder, catalog, kinds, options, logger, AttachmentsAsync);
        amendments = new AmendmentWriter(store, selector, preparation, workerList, checkouts, caller, swarm, worktrees,
            verifier, repairEngine, steerer, paths, options, logger);
        planner = new JobPlanner(
            eventLog,
            selector,
            preparation,
            workerList,
            checkouts,
            caller,
            early,
            new PlanReuser(eventLog, store, swarm, options, logger),
            swarm,
            catalog,
            kinds,
            options,
            AttachmentsAsync,
            time,
            logger);

        var repairs = new IntegrationRepair(repairEngine, worktrees, logger);
        var protection = new TestProtection(eventLog, store, worktrees, options, logger);
        var integrationVerifier = new IntegrationVerifier(verifier, protection, repairs, ender);
        var branchRepairs = new BranchRepairs(repairs.RepairAsync, integrationVerifier.RetestAsync,
            protection.UndoneProductionFilesAsync, repairs.RollBackAsync);
        var undo = new RepairUndo(store, artifacts, verifier.ReuseAsync);
        var checkStep = new CheckStep(checks, branchRepairs, undo, options);
        finisher = new JobFinisher(
            eventLog,
            new IntegrationMerger(eventLog, ender, integrator, repairs, worktrees, paths),
            integrationVerifier,
            new IntegrationReviewer(
                new CriticStep(eventLog, critic, catalog, worktrees, protection, repairs, options, logger),
                new ReproStep(eventLog, worktrees, verifier, paths, options, logger),
                new TestStrengthStep(eventLog, worktrees, verifier, paths, options, logger),
                checkStep, verifier, ender, options),
            new JobAutoMerger(eventLog, store, merger, projects, exporter, logger),
            checkStep,
            new VisualStep(visualCritic, checkStep, kinds, sheet, artifacts, stageRunner, store, options, AttachmentsAsync),
            new TextReviewStep(textCritic, checkStep, kinds, stageRunner, store, workspaces, paths, options),
            new FinalRender(checks, probe, artifacts, stageRunner, store, branchRepairs, undo, options),
            ender);
        raceFinisher = new RaceFinisher(
            eventLog, finisher, verifier, worktrees, store, options, critic, tieJudge, paths, logger);
    }

    /// <param name="ct">Cancelled by a user cancel or by the shutdown.</param>
    /// <param name="shutdown">Tells a shutdown apart from a user cancel.</param>
    /// <param name="resume">Set when an interrupted job runs again: its saved plan is reused and finished subtasks are kept.</param>
    /// <param name="conversation">
    /// The earlier jobs of the thread when whoever prepared the job already built them; null = built here.
    /// </param>
    public async Task RunAsync(
        string jobId, JobCreated job, CancellationToken ct, CancellationToken shutdown, JobResume? resume = null,
        Conversation? conversation = null)
    {
        // The job span; its outcome tags come from the terminal event written by JobEventLog.
        using var span = CapatazTelemetry.StartJob(jobId, job);
        using var privacy = Privacy.DataScope.Enter(options.Value, job.RepoPath,
            sent => eventLog.AppendAsync(jobId, JobEventTypes.DataSent, sent));
        using var outputs = job.Question || job.Chat ? null : CommitOutputs(worktrees, kinds, jobId, job.Kind, job.RepoPath);
        using var economy = options.Value.FreeCalls.Active
            ? new FreeCallScope(callPaths.Root, jobId, options.Value.FreeCalls, callTime, reason =>
                eventLog.AppendAsync(jobId, JobEventTypes.JobPauseRequested, new JobPauseRequested(reason)).GetAwaiter().GetResult())
                { PendingTest = job.TestCommand ?? "" }
            : null;
        using var context = economy?.Enter();
        if (economy?.Enforcing == true && economy.Previous?.ResumeAt is { } until && until > callTime.GetUtcNow())
        {
            economy.Stop($"Free quota paused until {until:O}", until);
            await ender.AppendCancelledAsync(jobId, job.RepoPath, resume?.Succeeded ?? [], shutdown).ConfigureAwait(false);
            return;
        }
        using var linked = economy is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, economy.Token);
        await RunCoreAsync(jobId, job, linked?.Token ?? ct, shutdown, resume, conversation).ConfigureAwait(false);
    }

    /// <summary>
    /// Until disposed, the commits of the job take the outputs and the working files git ignores, for a kind whose workers write
    /// them; null for any other.
    /// </summary>
    internal static IDisposable? CommitOutputs(WorktreeManager worktrees, IKindRegistry kinds, string jobId, string? jobKind, string repo)
    {
        if (!JobKinds.CommitsOutputs(jobKind))
            return null;

        var name = JobKinds.Normalize(jobKind);
        var config = LoadConfig(repo);
        KindDefinition kind;
        try
        {
            kind = kinds.Resolve(name, config);
        }
        catch (InvalidDataException)
        {
            kind = kinds.Resolve(name, null);
        }
        // What the setup put in the worktree is there to be read, not delivered.
        string[] copied = [.. config?.CopyFiles ?? [], .. config?.CopyDirectories ?? [], .. config?.LinkDirectories ?? []];
        return worktrees.CommitIgnored(JobIntegrator.BranchPrefix(jobId),
            [.. kind.Outputs.Select(o => o.Glob), .. kind.ContractFiles, .. kind.WorkingFiles ?? []],
            [.. FolderAdoption.LargeFiles(repo), .. copied], copied);
    }

    private async Task RunCoreAsync(
        string jobId, JobCreated job, CancellationToken ct, CancellationToken shutdown, JobResume? resume,
        Conversation? conversation)
    {
        IReadOnlyList<string> completed = resume?.Succeeded ?? [];
        // Subtasks started while the lead streamed the plan and kept by it; handed to the scheduler, or stopped below.
        var early = new List<EarlySubtask>();
        var earlyHanded = false;
        try
        {
            if (job.Profile is { } profileName)
            {
                var history = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
                var previousTeam = history.LastOrDefault(e => e.Type == JobEventTypes.TeamCreated)?.GetPayload<TeamCreated>();
                var snapshot = previousTeam?.Lead ?? new LeadSnapshot(options.Value.Lead.Provider,
                    options.Value.Lead.Model, options.Value.Lead.Effort, options.Value.Lead.Fallback);
                var profile = previousTeam?.Profile ?? teamProfiles.Resolve(profileName, snapshot, RepoConfig.Load(job.RepoPath));
                job = job with { Team = profile, Approval = job.Approval ?? profile.Approval };
                if (previousTeam is null)
                    await eventLog.AppendAsync(jobId, JobEventTypes.TeamCreated, new TeamCreated(profile, snapshot)).ConfigureAwait(false);
            }
            if (resume is null && JobPlanner.ShouldStage(job, options.Value.Swarm))
                job = job with { PlanOnly = true };
            if (job.GitSync is not null)
            {
                await SyncAsync(jobId, job, ct).ConfigureAwait(false);
                return;
            }

            // Only a warning on the job: not awaited, so asking the remote delays nothing.
            if (!job.Chat)
                _ = behindNotifier?.StartAsync(jobId, job);

            // The earlier jobs of the thread: every worker of this job gets them. Built once; not again when given.
            conversation ??= string.IsNullOrWhiteSpace(job.ContinuesFrom)
                ? null
                : await ConversationBuilder.BuildAsync(store, job.ContinuesFrom, options.Value.ContextMaxChars, ct).ConfigureAwait(false);
            var context = conversation?.Text;
            // What the lead and the workers read also carries the cited issues and the tests that may change; escalation keeps the original request.
            var work = JobPrompts.ForWorkers(job);

            // The other sessions of the project; read once, by the direct answer or while the plan is made. Never throws.
            Task<BoardNote?>? sessions = null;
            Task<BoardNote?> SessionsAsync() => sessions ??= preparation.SessionsAsync(jobId, job, ct);

            // A resumed job that already has a plan stays on it.
            // Chat jobs also arrive here: the answerer runs them against the workspace MCP servers, no repository needed.
            if ((job.Question || job.Chat) && !job.PlanOnly && options.Value.DirectAnswer && answerer is not null && resume?.Plan is null)
            {
                var direct = await answerer.TryAnswerAsync(
                    jobId, job, work, context, () => preparation.RepoMapAsync(job, ct), SessionsAsync, ct, shutdown).ConfigureAwait(false);
                if (direct is not null)
                {
                    if (direct.FailureReason is { } failure)
                        await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(failure, [], direct.FailureKind, null, FailureCategoryClassifier.Classify(failure))).ConfigureAwait(false);
                    else
                        await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], Answer: direct.Answer)).ConfigureAwait(false);
                    return;
                }
            }

            // Never downgrade a conversation or a required tool to a scheduler run with other permissions.
            if (job.Chat || job.WebSearch || (job.Question && job.McpServers is { Count: > 0 }))
            {
                await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed,
                    new JobFailed("Nenhum executor disponível para responder diretamente com as permissões solicitadas.", [], null, null, FailureCategoryClassifier.Classify("Nenhum executor disponível para responder diretamente com as permissões solicitadas."))).ConfigureAwait(false);
                return;
            }

            // A command whose program cannot be found would fail every verification after the lead and the workers were
            // paid for: the job stops here instead.
            if (await CommandNotFoundReasonAsync(job, ct).ConfigureAwait(false) is { } missing)
            {
                await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(missing, completed, CommandNotFound, null, FailureCategoryClassifier.Classify(missing))).ConfigureAwait(false);
                return;
            }

            // What earlier jobs learned about the repository; read once while the plan is made and given to the lead and
            // to every subtask, so the job gets a single memory.injected. Never throws.
            var memoryTask = preparation.MemoryAsync(jobId, work, ct);
            var sessionsTask = SessionsAsync();
            var plan = resume?.Plan
                ?? await planner.PlanAsync(jobId, work, context, memoryTask, sessionsTask, ct, resume is null ? early : null).ConfigureAwait(false);
            if (plan is null)
                return; // job.failed is already written

            if (job.PlanOnly)
            {
                await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], [])).ConfigureAwait(false);
                return;
            }

            // The plan, not the wording of the request, says whether there is a voice to make.
            if (await VoiceMissingReasonAsync(job, plan, ct).ConfigureAwait(false) is { } voiceless)
            {
                await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(voiceless, completed, VoiceMissing, null, FailureCategoryClassifier.Classify(voiceless))).ConfigureAwait(false);
                return;
            }

            var repoMap = job.Question || options.Value.ContextPacket.Enabled
                ? await preparation.RepoMapAsync(job, ct).ConfigureAwait(false)
                : null;

            var timeoutSeconds = job.Question ? options.Value.QuestionTimeoutSeconds : options.Value.SubtaskTimeoutSeconds;
            var result = await scheduler.RunAsync(
                jobId, job.Question ? plan : await issues.WithCitedIssuesAsync(job, plan, ct).ConfigureAwait(false),
                work, timeoutSeconds, ct, resume?.Succeeded, repoMap, context,
                await memoryTask.ConfigureAwait(false), StartedEarly(), resume?.Continues, shutdown,
                await eventLog.MaxParallelAsync(jobId).ConfigureAwait(false),
                await amendments.ForAsync(jobId, job, plan).ConfigureAwait(false),
                (await sessionsTask.ConfigureAwait(false))?.Text).ConfigureAwait(false);
            completed = result.Completed;
            if (FreeCallScope.Current?.Paused == true)
                ct.ThrowIfCancellationRequested();
            plan = result.Plan ?? plan;
            if (job.Question)
                await DeleteSubtaskBranchesAsync(jobId, job.RepoPath, plan).ConfigureAwait(false);

            if (result.Cancelled)
                await ender.AppendCancelledAsync(jobId, job.RepoPath, completed, shutdown).ConfigureAwait(false);
            else if (job.Race is > 1 && !job.Question)
                await raceFinisher.FinishRaceAsync(jobId, job, plan, result, context, ct, shutdown).ConfigureAwait(false);
            else if (result.Succeeded && job.Question)
                await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, completed, [], null, null)).ConfigureAwait(false);
            // With a test base, the work it started from was never accepted: it is verified even when nothing was added to it.
            else if (result.Succeeded && job.TestBase is null && await eventLog.ChangedNothingAsync(jobId).ConfigureAwait(false))
                await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, completed, result.Branches)).ConfigureAwait(false);
            else if (result.Succeeded || await DeliversPartAsync(jobId, result).ConfigureAwait(false))
                await finisher.IntegrateAndFinishAsync(jobId, job, plan, result, context, ct, shutdown).ConfigureAwait(false);
            else
            {
                var reason = $"{result.FailureReason ?? "job failed"}; completed: [{string.Join(", ", result.Completed)}]";
                if (result.FailureKind is not (JobScheduler.BudgetExceeded or JobScheduler.PrivacyRefused or WorkerFailures.OutOfCredit or VoiceMissing))
                    await ender.EscalateAsync(jobId, job, reason, []).ConfigureAwait(false);
                await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, result.Completed, result.FailureKind, null, FailureCategoryClassifier.Classify(result.FailureCause ?? reason), Detail: result.FailureDetail)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ender.AppendCancelledAsync(jobId, job.RepoPath, completed, shutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (FreeCallScope.Current?.Paused == true)
            {
                await ender.AppendCancelledAsync(jobId, job.RepoPath, completed, shutdown).ConfigureAwait(false);
                return;
            }
            logger.LogError(ex, "Job {JobId} crashed", jobId);
            await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"internal error: {ex.Message}", completed, null, null, FailureCategoryClassifier.Classify($"internal error: {ex.Message}"))).ConfigureAwait(false);
        }
        finally
        {
            // Early subtasks the scheduler never got (the job stopped between the plan and the run) must not keep running.
            if (!earlyHanded)
                foreach (var started in early)
                    await started.StopAsync().ConfigureAwait(false);
            // The Codex threads kept for this job's runs are not continued by any other job.
            codexThreads?.ForgetSession(jobId);
        }

        async Task<bool> DeliversPartAsync(string id, ScheduleResult result) =>
            options.Value.Swarm.PartialDelivery && result is { Missing.Count: > 0, Completed.Count: > 0 } && !job.Question
                && !await eventLog.ChangedNothingAsync(id, result.Completed).ConfigureAwait(false);

        IReadOnlyCollection<EarlySubtask>? StartedEarly()
        {
            earlyHanded = true;
            return early.Count == 0 ? null : early;
        }
    }

    /// <summary>
    /// Why the job's test or build command cannot start (its program is not on PATH nor in the repository), or a program a
    /// motion or document job's stages need is missing; null when all can, when the check is off, or for a job that verifies nothing (a
    /// question, a plan only).
    /// </summary>
    private async Task<string?> CommandNotFoundReasonAsync(JobCreated job, CancellationToken ct)
    {
        if (!options.Value.ValidateCommands || job.Question || job.PlanOnly)
            return null;
        foreach (var (kind, command) in new[] { ("test", job.TestCommand), ("build", job.BuildCommand) })
        {
            if (string.IsNullOrWhiteSpace(command))
                continue;
            if (Processes.CommandCheck.MissingProgram(command, job.RepoPath) is { } program)
                return $"{kind} command cannot run: '{program}' was not found on PATH or in the repository (command: {command})";
        }

        if (JobKinds.Normalize(job.Kind) == JobKinds.Document)
        {
            var files = await stageRunner.ListFilesAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false);
            var config = LoadConfig(job.RepoPath);
            var (engine, entry, _) = await DocumentEngines.DetectAsync(files, config,
                (path, token) => stageRunner.ReadFileAsync(job.RepoPath, job.BaseCommit, path, token), ct).ConfigureAwait(false);
            // An empty repository does not say the engine yet: the job may write either.
            if (entry is null && string.IsNullOrWhiteSpace(config?.Engine))
                return null;
            return Processes.ExecutableResolver.Resolve(engine.Program) is null
                ? $"render command cannot run: '{engine.Program}' was not found on PATH; {engine.InstallHint}"
                : null;
        }
        if (JobKinds.Normalize(job.Kind) != JobKinds.Motion)
            return null;
        var media = options.Value.Media;
        foreach (var (kind, program) in new[] { ("probe", media.FfprobePath), ("media", media.FfmpegPath), ("render", "npx") })
        {
            if (Processes.ExecutableResolver.Resolve(program) is null)
                return $"{kind} command cannot run: '{program}' was not found on PATH or in the repository (command: {program})";
        }
        return null;
    }

    /// <summary>Why the voice the plan asks for cannot be made on this machine; null when it can, or the plan asks for none.</summary>
    private async Task<string?> VoiceMissingReasonAsync(JobCreated job, Plan plan, CancellationToken ct)
    {
        if (!options.Value.ValidateCommands || job.Question || JobKinds.Normalize(job.Kind) != JobKinds.Motion || !plan.Subtasks.Any(ContractPreparer.Speaks))
            return null;
        // A film that already has its voice, in a thread, may not need a new one: the contract tells.
        return await stageRunner.ReadFileAsync(job.RepoPath, job.BaseCommit, "narration/words.json", ct).ConfigureAwait(false) is null
            && await NarrationVoice.MissingAsync(commands, job.RepoPath, ct).ConfigureAwait(false) is { } voice
            ? NarrationVoice.Message(voice) : null;
    }

    private static RepoConfig? LoadConfig(string repo)
    {
        try
        {
            return RepoConfig.Load(repo);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private async Task SyncAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        var outcome = gitSyncer is null || GitSyncRequest.Parse(job.Prompt) is not { } request
            ? new GitSyncOutcome(null, "this server cannot run the git request")
            : await gitSyncer.RunAsync(
                jobId, job.RepoPath, request, job.TestCommand ?? job.BuildCommand, ct).ConfigureAwait(false);
        if (outcome.FailureReason is { } failure)
            await eventLog.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(failure, [], null, null, FailureCategoryClassifier.Classify(failure))).ConfigureAwait(false);
        else
            await eventLog.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], Answer: outcome.Report)).ConfigureAwait(false);
    }

    /// <inheritdoc cref="LeadSelector.ComplexityTier"/>
    public static LeadTier? ComplexityTier(CapatazOptions root, string leadName, string? complexity) =>
        LeadSelector.ComplexityTier(root, leadName, complexity);

    /// <summary>A question leaves nothing behind. A failed cleanup is logged and does not change the job's result.</summary>
    private async Task DeleteSubtaskBranchesAsync(string jobId, string repo, Plan plan)
    {
        foreach (var subtask in plan.Subtasks)
        {
            var branch = JobScheduler.BranchName(jobId, subtask.Id);
            try
            {
                // A question that ran in the shared worktree never created its branch.
                if (!await worktrees.BranchExistsAsync(repo, branch, CancellationToken.None).ConfigureAwait(false))
                    continue;
                await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch}", jobId, branch);
            }
        }
    }

    /// <inheritdoc cref="TestProtection.OwnTestCommand"/>
    public static string OwnTestCommand(string testCommand, TestOverlay overlay) =>
        TestProtection.OwnTestCommand(testCommand, overlay);
}
