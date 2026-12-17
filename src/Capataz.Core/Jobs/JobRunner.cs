using System.Diagnostics;
using System.Text;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Telemetry;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Capataz.Core.Api;

using Capataz.Core.Projects;

namespace Capataz.Core.Jobs;

/// <summary>
/// Drives one job: asks the lead for a plan (up to two attempts), validates it, runs it, integrates the subtask branches,
/// verifies the integration (repairing it when needed) and writes the terminal event. A question job only runs the
/// plan: its branches are deleted and nothing is integrated, verified, repaired or escalated. A job whose subtasks all
/// succeeded without changing any file is not integrated or verified either. A question whose worker answers in place
/// skips the plan, the scheduler and the worktrees (see <see cref="DirectAnswerer"/>).
/// </summary>
public sealed class JobRunner(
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
    ToolCallRecorder? recorder = null)
{
    public const int MaxPlanAttempts = 2;
    public const string ShutdownReason = "interrupted (server shutting down)";
    public const string CancelledReason = "cancelled";
    public const string NeedsHuman = "needs_human";

    /// <summary>Failure kind of a job stopped before the lead because its test or build command names a program that cannot be found.</summary>
    public const string CommandNotFound = "test_command_not_found";

    private const int EscalationOutputLines = 30;

    /// <summary>The subtask id the live stream gives to the lead's output.</summary>
    public const string LeadSubtaskId = "lead";

    private readonly GitClient _git = new();
    private readonly IModelPolicy _policy = policy ?? new ModelPolicy(store, options, budget, catalog);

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
        // The job span; its outcome tags come from the terminal event written in AppendAsync.
        using var span = CapatazTelemetry.StartJob(jobId, job);
        await RunCoreAsync(jobId, job, ct, shutdown, resume, conversation).ConfigureAwait(false);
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
            if (job.GitSync is not null)
            {
                await SyncAsync(jobId, job, ct).ConfigureAwait(false);
                return;
            }

            // The earlier jobs of the thread: every worker of this job gets them. Built once; not again when given.
            conversation ??= string.IsNullOrWhiteSpace(job.ContinuesFrom)
                ? null
                : await ConversationBuilder.BuildAsync(store, job.ContinuesFrom, options.Value.ContextMaxChars, ct).ConfigureAwait(false);
            var context = conversation?.Text;
            // What the lead and the workers read also carries the cited issues; escalation keeps the original request.
            var work = WithIssues(job);

            // A resumed job that already has a plan stays on it.
            // Chat jobs also arrive here: the answerer runs them against the workspace MCP servers, no repository needed.
            if ((job.Question || job.Chat) && !job.PlanOnly && options.Value.DirectAnswer && answerer is not null && resume?.Plan is null)
            {
                var direct = await answerer.TryAnswerAsync(
                    jobId, job, work, context, () => RepoMapAsync(job, ct), ct, shutdown).ConfigureAwait(false);
                if (direct is not null)
                {
                    if (direct.FailureReason is { } failure)
                        await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(failure, [], direct.FailureKind, null, FailureCategoryClassifier.Classify(failure))).ConfigureAwait(false);
                    else
                        await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], Answer: direct.Answer)).ConfigureAwait(false);
                    return;
                }
            }

            // A chat without a repository has no folder of its own for the scheduler: if it was not answered above it ends
            // here, never in the folder of the server.
            if (job.Chat && string.IsNullOrWhiteSpace(job.RepoPath))
            {
                await AppendAsync(jobId, JobEventTypes.JobFailed,
                    new JobFailed("A conversa sem repositório não pôde ser respondida: nenhum worker respondeu direto.", [], null, null, FailureCategoryClassifier.Classify("A conversa sem repositório não pôde ser respondida: nenhum worker respondeu direto."))).ConfigureAwait(false);
                return;
            }

            // A command whose program cannot be found would fail every verification after the lead and the workers were
            // paid for: the job stops here instead.
            if (CommandNotFoundReason(job) is { } missing)
            {
                await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(missing, completed, CommandNotFound, null, FailureCategoryClassifier.Classify(missing))).ConfigureAwait(false);
                return;
            }

            // What earlier jobs learned about the repository; read while the plan is made. Never throws.
            var memoryTask = MemoryAsync(work, ct);
            var plan = resume?.Plan
                ?? await PlanAsync(jobId, work, context, memoryTask, ct, resume is null ? early : null).ConfigureAwait(false);
            if (plan is null)
                return; // plan.rejected and job.failed are already written

            if (job.PlanOnly)
            {
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], [])).ConfigureAwait(false);
                return;
            }

            var repoMap = job.Question ? await RepoMapAsync(job, ct).ConfigureAwait(false) : null;
            var result = await scheduler.RunAsync(
                jobId, job.Question ? plan : await WithCitedIssuesAsync(job, plan, ct).ConfigureAwait(false),
                work, options.Value.SubtaskTimeoutSeconds, ct, resume?.Succeeded, repoMap, context,
                await memoryTask.ConfigureAwait(false), StartedEarly()).ConfigureAwait(false);
            completed = result.Completed;
            if (job.Question)
                await DeleteSubtaskBranchesAsync(jobId, job.RepoPath, plan).ConfigureAwait(false);

            if (result.Cancelled)
                await AppendCancelledAsync(jobId, job.RepoPath, completed, shutdown).ConfigureAwait(false);
            else if (job.Race is > 1 && !job.Question)
                await FinishRaceAsync(jobId, job, plan, result, context, ct, shutdown).ConfigureAwait(false);
            else if (result.Succeeded && job.Question)
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, completed, [], null, null)).ConfigureAwait(false);
            else if (result.Succeeded && await ChangedNothingAsync(jobId).ConfigureAwait(false))
                await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, completed, result.Branches)).ConfigureAwait(false);
            else if (result.Succeeded)
                await IntegrateAndFinishAsync(jobId, job, plan, result, context, ct, shutdown).ConfigureAwait(false);
            else
            {
                var reason = $"{result.FailureReason ?? "job failed"}; completed: [{string.Join(", ", result.Completed)}]";
                if (result.FailureKind is not (JobScheduler.BudgetExceeded or WorkerFailures.OutOfCredit))
                    await EscalateAsync(jobId, job, reason, []).ConfigureAwait(false);
                await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(reason, result.Completed, result.FailureKind, null, FailureCategoryClassifier.Classify(result.FailureCause ?? reason))).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AppendCancelledAsync(jobId, job.RepoPath, completed, shutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {JobId} crashed", jobId);
            await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"internal error: {ex.Message}", completed, null, null, FailureCategoryClassifier.Classify($"internal error: {ex.Message}"))).ConfigureAwait(false);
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

        IReadOnlyCollection<EarlySubtask>? StartedEarly()
        {
            earlyHanded = true;
            return early.Count == 0 ? null : early;
        }
    }

    /// <summary>
    /// Why the job's test or build command cannot start (its program is not on PATH nor in the repository); null when both
    /// can, when the check is off, or for a job that verifies nothing (a question, a plan only).
    /// </summary>
    private string? CommandNotFoundReason(JobCreated job)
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
        return null;
    }

    private async Task SyncAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        var outcome = gitSyncer is null || GitSyncRequest.Parse(job.Prompt) is not { } request
            ? new GitSyncOutcome(null, "this server cannot run the git request")
            : await gitSyncer.RunAsync(
                jobId, job.RepoPath, request, job.TestCommand ?? job.BuildCommand, ct).ConfigureAwait(false);
        if (outcome.FailureReason is { } failure)
            await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(failure, [], null, null, FailureCategoryClassifier.Classify(failure))).ConfigureAwait(false);
        else
            await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], [], Answer: outcome.Report)).ConfigureAwait(false);
    }

    /// <summary>Returns the validated plan, or null after writing plan.rejected and job.failed.</summary>
    /// <param name="early">
    /// Receives the subtasks started while the plan was streamed and kept by the final plan (see
    /// <see cref="LeadOptions.StreamPlan"/>); null = the plan is not streamed.
    /// </param>
    private async Task<Plan?> PlanAsync(
        string jobId, JobCreated job, string? context, Task<string?> memoryTask, CancellationToken ct,
        List<EarlySubtask>? early = null)
    {
        // Subtasks started early by the attempt under way; the final plan keeps or discards them.
        var live = new List<EarlySubtask>();
        try
        {
            return await PlanCoreAsync(jobId, job, context, memoryTask, ct, early, live).ConfigureAwait(false);
        }
        catch
        {
            await DiscardEarlyAsync(jobId, job.RepoPath, live, EarlyDiscardReasons.Stopped).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Plan?> PlanCoreAsync(
        string jobId, JobCreated job, string? context, Task<string?> memoryTask, CancellationToken ct,
        List<EarlySubtask>? early, List<EarlySubtask> live)
    {
        // A race does not ask the lead: every contestant gets the whole request.
        if (job.Race is > 1)
        {
            var race = RaceRoster.Plan(job.Prompt, job.AllowedWorkers);
            await AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, race, [], [])).ConfigureAwait(false);
            var contestants = race.Subtasks
                .Select(s => new RaceContestant(s.Id, s.Worker, FamilyOf(s.Worker, options.Value)))
                .ToList();
            await AppendAsync(jobId, JobEventTypes.RaceStarted, new RaceStarted(contestants)).ConfigureAwait(false);
            return race;
        }

        if (job.SkipPlan)
        {
            var plan = SyntheticPlan(job);
            await AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], [])).ConfigureAwait(false);
            return plan;
        }

        var lean = options.Value.Lead.Lean;
        var attempts = new List<LeadUsage>();
        string? previousError = null;

        var leadPrompt = WithConversation(job.Prompt, context);
        PrewarmVerification(jobId, job);
        // The map, the workers and the checkout do not depend on each other. A reused plan needs only the workers, so the
        // map and the checkout start after the lookup.
        var workersTask = LeadWorkersAsync(job, ct);
        var cacheKey = PlanCache.Key(
            leadPrompt, job.BaseCommit, job.AllowedWorkers, lead.Name, LeadModel(options.Value, lead.Name),
            job.BuildCommand, job.PriorFailure, job.ReproTest, job.Question, ArmStatistics.RepoKey(job.RepoPath),
            job.ExecutesPlan);
        if (await ReusedPlanAsync(jobId, cacheKey, workersTask, job.Prompt, ct).ConfigureAwait(false) is { } reused)
            return reused;
        var mapTask = RepoMapAsync(job, ct);
        // The lead explores the commit the job starts from, which may differ from what the repository has checked out.
        var checkoutTask = LeadCheckoutAsync(jobId, job, ct);
        var webResearchTask = WebResearchAsync(jobId, job, ct);
        try
        {
            await Task.WhenAll(mapTask, workersTask, checkoutTask, memoryTask, webResearchTask).ConfigureAwait(false);
        }
        catch
        {
            if (checkoutTask.IsCompletedSuccessfully)
                await checkoutTask.Result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var repoMap = mapTask.Result;
        var memoryBlock = memoryTask.Result;
        var webResearch = webResearchTask.Result;
        var (workers, workerSignals) = workersTask.Result;
        await using var checkout = checkoutTask.Result;
        // With StreamPlan, root subtasks start while the lead writes the plan (a question or a plan to approve runs nothing).
        var streamPlan = early is not null && options.Value.Lead.StreamPlan && !job.Question && !job.PlanOnly;

        async Task StartEarlyAsync(Subtask streamed, int attempt, long elapsedMs, int known)
        {
            try
            {
                var subtask = await WithCitedIssuesAsync(job, streamed, ct).ConfigureAwait(false);
                await AppendAsync(jobId, JobEventTypes.PlanEarlyDispatched, new EarlySubtaskDispatched(attempt, streamed, elapsedMs))
                    .ConfigureAwait(false);
                live.Add(await scheduler.StartEarly(
                    jobId, subtask, streamed, job, options.Value.SubtaskTimeoutSeconds, attempt, elapsedMs, known, ct,
                    context, memoryBlock));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The subtask then starts with the final plan, as without streaming.
                logger.LogWarning(ex, "Job {JobId}: could not start subtask {Subtask} early", jobId, streamed.Id);
            }
        }

        // The explorer arm of the trial: a read-only run in the lead's checkout, whose handoff goes into the lead prompt.
        var explorerHandoff = job.ExplorerTrial is { Arm: ExplorerTrial.Explorer } trial
            ? await ExploreAsync(jobId, job, checkout.Directory, trial.Worker, repoMap, ct).ConfigureAwait(false)
            : null;
        var referencedFiles = await ReferencedFilesReader.ReadAsync(checkout.Directory, leadPrompt, ct: ct, sourceRoot: job.RepoPath).ConfigureAwait(false);

        // Running out of turns gets one extra attempt per job, told to answer without exploring.
        var replanned = false;
        var outOfTurns = false;
        var maxAttempts = MaxPlanAttempts;
        // Leads out for this job: each one that failed on its provider hands the plan to the next that has not.
        var failedLeads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var escalatedFromDirect = !string.IsNullOrWhiteSpace(job.PriorFailure);
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var tier = ComplexityTier(options.Value, lead.Name, job.Decision?.Complexity);
            var choice = await _policy.ChooseAsync(
                new PolicyRequest(CallRole.Lead, jobId, null, attempt, 0, lead.Name, tier?.Model, tier?.Effort,
                    fallbackLead is null ? [] : [fallbackLead.Name], job.ForceClaude, RouteReasons.Plan,
                    EscalatedFromDirect: escalatedFromDirect, Complexity: job.Decision?.Complexity),
                ct).ConfigureAwait(false);
            if (!choice.Proceed)
            {
                await AppendAsync(jobId, JobEventTypes.JobFailed,
                    new JobFailed($"plan not requested: {choice.StopReason}", [], JobScheduler.BudgetExceeded, null, FailureCategoryClassifier.Classify($"plan not requested: {choice.StopReason}"))).ConfigureAwait(false);
                return null;
            }
            var active = choice.Route.Reason == RouteReasons.LeadFallback ? fallbackLead!
                : string.Equals(choice.Route.Worker, lead.Name, StringComparison.OrdinalIgnoreCase) ? lead
                : string.Equals(choice.Route.Worker, fallbackLead?.Name, StringComparison.OrdinalIgnoreCase) ? fallbackLead!
                : resolveLead?.Invoke(choice.Route.Worker) ?? lead;
            if (active is GeminiLead { IsAvailable: false } && fallbackLead is not null
                && !ReservedWorkers.Blocks(fallbackLead.Name, options.Value, job.Decision?.Complexity, job.ForceClaude)
                && await ReserveLeadAllowedAsync(jobId, job.ForceClaude, ct).ConfigureAwait(false))
                active = fallbackLead;

            // A lead that failed on the provider (quota, rate limit, auth, infrastructure) or whose circuit is open does not
            // get the next attempt: the reserve lead takes it, with a model of its own.
            var planModel = choice.Route.Model;
            if ((failedLeads.Contains(active.Name) || health?.IsAvailable(active.Name) == false)
                && await NextLeadAsync(jobId, job.ForceClaude, job.Decision?.Complexity, failedLeads, active.Name, ct).ConfigureAwait(false) is { } next)
            {
                active = next;
                planModel = null;
            }

            await AppendAsync(jobId, JobEventTypes.PlanRequested, new PlanRequested(attempt, active.Name, lean, previousError, choice.Route)).ConfigureAwait(false);

            var clock = Stopwatch.StartNew();
            var onLine = LeadLineSink(jobId, quietDeltas: streamPlan);
            if (streamPlan)
            {
                var picker = new EarlySubtaskPicker(workers);
                var sink = onLine;
                var number = attempt;
                onLine = async line =>
                {
                    if (sink is not null)
                        await sink(line).ConfigureAwait(false);
                    foreach (var subtask in picker.Feed(line))
                        await StartEarlyAsync(subtask, number, clock.ElapsedMilliseconds, Math.Max(2, picker.Started)).ConfigureAwait(false);
                };
            }

            // One recorded run per planning attempt: the lead's tool calls go to the job's activity log.
            var calls = recorder?.Begin(jobId, jobId, LeadSubtaskId, ToolCallSource.Lead, active.Name);
            if (calls is not null)
            {
                var inner = onLine;
                onLine = line =>
                {
                    calls.Feed(line);
                    return inner is null ? ValueTask.CompletedTask : inner(line);
                };
            }

            var singleShot = outOfTurns
                || (attempt == 1 && !string.IsNullOrWhiteSpace(explorerHandoff) && options.Value.Lead.ExplorerSingleShot);
            LeadResult result;
            try
            {
                result = await active.PlanAsync(
                    new LeadRequest(
                        checkout.Directory, leadPrompt, workers, job.BuildCommand, outOfTurns ? null : previousError,
                        planModel, repoMap, job.PriorFailure, workerSignals, ReproTest: job.ReproTest, Effort: choice.Route.Effort,
                        OnLine: onLine, Memory: memoryBlock, OutOfTurns: outOfTurns, Explorer: explorerHandoff,
                        ProtectedPaths: ProtectedFiles.Describe(ProtectedFiles.For(options.Value.ProtectedFiles, job.Prompt)),
                        SingleShot: singleShot,
                        WebResearch: webResearch,
                        ExecutesPlan: job.ExecutesPlan,
                        SimpleWorkers: catalog is null ? null : [.. workers.Where(w => catalog.Get(w).SimpleOnly)],
                        Complexity: job.Decision?.Complexity,
                        ReferencedFiles: referencedFiles),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new LeadResult(null, $"lead failed: {ex.Message}", new LeadUsage(null, null, 0, null, lean));
            }
            finally
            {
                calls?.Dispose();
            }
            attempts.Add(result.Usage);
            outOfTurns = false;

            if (result.Plan is not null)
            {
                health?.RecordSuccess(active.Name);
                failedLeads.Remove(active.Name);
            }
            else if (result.ModelOnly || IsProviderFailure(result.Error))
            {
                failedLeads.Add(active.Name);
                if (!result.ModelOnly)
                    health?.RecordFailure(active.Name, result.Error!);
                // A provider that is down says nothing about the request: it does not use up one of the planning attempts
                // while another lead is left.
                if (await NextLeadAsync(jobId, job.ForceClaude, job.Decision?.Complexity, failedLeads, active.Name, ct).ConfigureAwait(false) is not null)
                    maxAttempts++;
            }

            if (result.Plan is null)
            {
                await DiscardEarlyAsync(jobId, job.RepoPath, live, EarlyDiscardReasons.PlanInvalid).ConfigureAwait(false);
                previousError = result.Error ?? "the lead returned no plan";
                if (result.HitMaxTurns && !replanned && options.Value.Lead.ReplanOnMaxTurns)
                {
                    replanned = outOfTurns = true;
                    if (attempt == maxAttempts)
                        maxAttempts++;
                    await AppendAsync(jobId, JobEventTypes.PlanReplan, new PlanReplan(attempt, previousError)).ConfigureAwait(false);
                }
                continue;
            }

            var validation = PlanValidator.Validate(result.Plan, workers, job.Prompt, p => ReferencedFilesReader.Exists(checkout.Directory, p));
            if (validation.IsValid && validation.Plan is { } valid)
            {
                var kept = new List<EarlySubtask>();
                foreach (var started in live)
                {
                    if (EarlyDiscardReasons.Verdict(started.Subtask, valid) is { } why)
                        await DiscardEarlyAsync(jobId, job.RepoPath, [started], why).ConfigureAwait(false);
                    else
                        kept.Add(started);
                }
                live.Clear();
                early?.AddRange(kept);
                var firstMs = kept.Count > 0 ? kept.Min(k => k.ElapsedMs) : clock.ElapsedMilliseconds;
                await AppendAsync(jobId, JobEventTypes.PlanCreated,
                    new PlanCreated(attempt, valid, validation.AddedDependencies, attempts, cacheKey,
                        EarlySubtasks: kept.Count > 0 ? kept.Select(k => k.Subtask.Id).ToList() : null,
                        FirstSubtaskMs: firstMs)).ConfigureAwait(false);
                return valid;
            }
            await DiscardEarlyAsync(jobId, job.RepoPath, live, EarlyDiscardReasons.PlanInvalid).ConfigureAwait(false);
            previousError = string.Join("; ", validation.Errors);
        }

        var reason = previousError ?? "no valid plan";
        await AppendAsync(jobId, JobEventTypes.PlanRejected, new PlanRejected(reason, attempts)).ConfigureAwait(false);
        await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed($"plan rejected: {reason}", [], null, null, FailureCategoryClassifier.Classify($"plan rejected: {reason}"))).ConfigureAwait(false);
        return null;
    }

    /// <summary>A Claude reserve lead takes over only while the Claude quota and call limits allow it.</summary>
    private Task<bool> ReserveLeadAllowedAsync(string jobId, bool force, CancellationToken ct) =>
        LeadAllowedAsync(fallbackLead?.Name, jobId, force, ct);

    private async Task<bool> LeadAllowedAsync(string? name, string jobId, bool force, CancellationToken ct) =>
        budget is null || !string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase)
        || (await budget.CheckClaudeCallAsync(jobId, force, ct).ConfigureAwait(false)).Action != BudgetAction.Refuse;

    /// <summary>
    /// The lead that takes over from <paramref name="current"/>: the reserve, the configured one or the escalation one,
    /// whichever first has not failed in this job, has no open circuit, is within the budget and is not kept for complex
    /// tasks (<see cref="RouterOptions.ComplexOnly"/>); null when none is left.
    /// </summary>
    private async Task<ILead?> NextLeadAsync(
        string jobId, bool force, string? complexity, HashSet<string> failed, string current, CancellationToken ct)
    {
        var escalation = options.Value.Lead.EscalationProvider is { } name && !string.IsNullOrWhiteSpace(name)
            ? resolveLead?.Invoke(name.Trim()) : null;
        foreach (var candidate in new[] { fallbackLead, lead, escalation })
        {
            if (candidate is null or GeminiLead { IsAvailable: false } or OpenRouterLead { IsAvailable: false }
                || failed.Contains(candidate.Name)
                || (!ReferenceEquals(candidate, lead) && ReservedWorkers.Blocks(candidate.Name, options.Value, complexity, force))
                || string.Equals(candidate.Name, current, StringComparison.OrdinalIgnoreCase)
                || health?.IsAvailable(candidate.Name) == false)
                continue;
            if (await LeadAllowedAsync(candidate.Name, jobId, force, ct).ConfigureAwait(false))
                return candidate;
        }
        return null;
    }

    /// <summary>Model/effort configured for the complexity the router estimated; null without one (current behavior) or for a non-Claude lead.</summary>
    public static LeadTier? ComplexityTier(CapatazOptions root, string leadName, string? complexity) =>
        string.Equals(leadName, "claude", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(complexity)
            && root.Lead.ByComplexity.TryGetValue(complexity, out var tier) ? tier : null;

    /// <summary>Does the lead's error come from the provider (quota, rate limit, auth or billing, infrastructure)?</summary>
    private static bool IsProviderFailure(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && FailureClassifier.Classify(error).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited
            or FailureClass.ProviderAuthOrBilling or FailureClass.TransientInfra;

    /// <summary>
    /// Stops subtasks started early, deletes their branches and writes plan.early_discarded for each; empties the list.
    /// A branch that cannot be deleted is only logged.
    /// </summary>
    private async Task DiscardEarlyAsync(string jobId, string repo, List<EarlySubtask> started, string reason)
    {
        foreach (var handle in started)
        {
            await handle.StopAsync().ConfigureAwait(false);
            var branch = JobScheduler.BranchName(jobId, handle.Subtask.Id);
            // The branch must be gone before the final plan's run of the same subtask creates it again. Another git command
            // on the repository (the other subtasks, the cancelled task's own cleanup) can hold a ref lock for a moment, and
            // `git branch -D` then fails without throwing: a few tries are made.
            for (var tries = 1; ; tries++)
            {
                try
                {
                    await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
                    if (!await worktrees.BranchExistsAsync(repo, branch, CancellationToken.None).ConfigureAwait(false))
                        break;
                }
                catch (Exception ex) when (tries < 5)
                {
                    logger.LogDebug(ex, "Job {JobId}: deleting the branch {Branch} failed; trying again", jobId, branch);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch} of an early subtask", jobId, branch);
                    break;
                }
                if (tries >= 5)
                {
                    logger.LogWarning("Job {JobId} could not delete the branch {Branch} of an early subtask", jobId, branch);
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200 * tries)).ConfigureAwait(false);
            }
            await AppendAsync(jobId, JobEventTypes.PlanEarlyDiscarded, new EarlySubtaskDiscarded(handle.Attempt, handle.Subtask.Id, reason))
                .ConfigureAwait(false);
        }
        started.Clear();
    }

    /// <summary>
    /// The plan of an earlier job with the same <paramref name="key"/> (see <see cref="PlanCache"/>), written again as
    /// this job's plan.created with <see cref="PlanCreated.ReusedFrom"/> and no lead attempts; null when reuse is off,
    /// there is none, it no longer validates against the workers or the lookup fails (only logged).
    /// </summary>
    private async Task<Plan?> ReusedPlanAsync(
        string jobId, string key, Task<(IReadOnlyList<string> Workers, string? Signals)> workersTask, string? jobPrompt, CancellationToken ct)
    {
        var o = options.Value.Lead;
        if (!o.ReusePlans)
            return null;
        try
        {
            var from = DateTimeOffset.UtcNow.AddDays(-Math.Max(0, o.ReusePlanDays));
            var found = await PlanCache.FindAsync(store, key, jobId, from, ct).ConfigureAwait(false);
            if (found is not { } hit)
                return null;
            var (source, sourceJob) = hit;
            var (workers, _) = await workersTask.ConfigureAwait(false);
            var sourceEvents = await store.ReadJobAsync(sourceJob, 0, ct).ConfigureAwait(false);
            var sourceState = JobProjection.Fold(sourceEvents, DateTimeOffset.UtcNow);
            var validation = PlanValidator.Validate(source.Plan, workers, jobPrompt, p => File.Exists(Path.Combine(sourceState.RepoPath, p)));
            if (!validation.IsValid || validation.Plan is not { } valid)
                return null;
            await AppendAsync(jobId, JobEventTypes.PlanCreated,
                new PlanCreated(1, valid, validation.AddedDependencies, [], key, sourceJob)).ConfigureAwait(false);
            return valid;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: could not look for a plan to reuse", jobId);
            return null;
        }
    }

    /// <summary>
    /// The rendered handoff of the explorer for the lead prompt; null without an explorer, when it fails (recorded as its
    /// scout.finished) or when it says nothing. Never fails the job.
    /// </summary>
    private async Task<string?> ExploreAsync(
        string jobId, JobCreated job, string directory, string worker, string? repoMap, CancellationToken ct)
    {
        if (explorer is null)
            return null;
        try
        {
            var handoff = await explorer.ExploreAsync(jobId, job, directory, worker, repoMap, ct).ConfigureAwait(false);
            if (handoff is null)
                return null;
            var leadOptions = options.Value.Lead;
            var text = leadOptions.ExplorerSingleShot && leadOptions.ExplorerMaxContextChars > 0
                ? ExplorerHandoffFormat.RenderWithContext(
                    handoff, directory, leadOptions.ExplorerMaxHandoffChars, leadOptions.ExplorerMaxContextChars)
                : ExplorerHandoffFormat.Render(handoff, leadOptions.ExplorerMaxHandoffChars);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the explorer failed; the lead plans without it", jobId);
            return null;
        }
    }

    private async Task<string?> WebResearchAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        if (webResearcher is null || !options.Value.Lead.WebResearch)
            return null;
        try
        {
            return await webResearcher.ResearchAsync(job.Prompt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: web research failed; continuing without it", jobId);
            return null;
        }
    }

    /// <summary>The model the configured lead plans with on its first attempt; part of the key of a reused plan.</summary>
    private static string? LeadModel(CapatazOptions root, string leadName) => leadName.ToLowerInvariant() switch
    {
        "codex" => root.Lead.CodexModel,
        "dsh" => root.Lead.DshModel,
        "gemini" => string.IsNullOrWhiteSpace(root.Lead.GeminiModel) ? root.Gemini.Model : root.Lead.GeminiModel,
        "openrouter" => root.OpenRouter.Models.FirstOrDefault(),
        "opencode" => root.OpenCode.Models.FirstOrDefault(),
        _ when root.Antigravity.Profiles.TryGetValue(leadName, out var profile) => profile.Model,
        _ when root.AcpWorkers.TryGetValue(leadName, out var acp) => acp.Model,
        _ => root.Lead.Model,
    };

    /// <summary>
    /// With the warm pool and <see cref="CapatazOptions.PrewarmOnPlan"/> on, readies a verification slot at the base commit
    /// while the lead plans. Not awaited: it never delays or fails the job; an error is only logged.
    /// </summary>
    private void PrewarmVerification(string jobId, JobCreated job)
    {
        var o = options.Value;
        if (!o.WarmPool || !o.PrewarmOnPlan)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await verifier.PrewarmAsync(jobId, job.RepoPath, job.BaseCommit, job.BuildCommand, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Job {JobId}: the verification prewarm failed", jobId);
            }
        });
    }

    /// <summary>The repository map at the job's base commit, or null when it is turned off or cannot be built.</summary>
    private async Task<string?> RepoMapAsync(JobCreated job, CancellationToken ct)
    {
        var leadOptions = options.Value.Lead;
        return leadOptions.RepoMap
            ? await RepoMap.BuildAsync(
                    _git, job.RepoPath, job.BaseCommit, leadOptions.RepoMapMaxChars, ct, leadOptions.RepoMapSymbols, job.Prompt)
                .ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// The repository memory relevant to the request, formatted for the prompts; null when it is off, there is no store,
    /// nothing is relevant or the store fails (a failure is only logged).
    /// </summary>
    private async Task<string?> MemoryAsync(JobCreated job, CancellationToken ct)
    {
        var o = options.Value.Memory;
        if (!o.Enabled || memory is null)
            return null;
        try
        {
            var items = await memory.RelevantAsync(
                ArmStatistics.RepoKey(job.RepoPath), job.Prompt, [], o.MaxItems, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            return RepoMemoryFormat.Render(items);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning(ex, "Could not read the repository memory of {Repo}", job.RepoPath);
            return null;
        }
    }

    /// <summary>
    /// Publishes each stdout line of the lead as worker.output and, when it is a tool call, as worker.activity, on the
    /// job's live stream with the subtask id "lead". Null without a hub. A new sink per attempt: the parser keeps the step.
    /// </summary>
    /// <param name="quietDeltas">
    /// Leaves out the <c>stream_event</c> lines of <c>--include-partial-messages</c>: they are chunks of messages that also
    /// arrive whole.
    /// </param>
    private Func<string, ValueTask>? LeadLineSink(string jobId, bool quietDeltas = false)
    {
        if (hub is null)
            return null;
        var activities = new WorkerActivityParser();
        return line =>
        {
            if (quietDeltas && line.StartsWith("{\"type\":\"stream_event\"", StringComparison.Ordinal))
                return ValueTask.CompletedTask;
            try
            {
                var now = DateTimeOffset.UtcNow;
                hub.Publish(StreamEvent.Transient(jobId, EventTypes.WorkerOutput, now, new { stream = "stdout", line }, jobId, LeadSubtaskId));
                if (activities.Feed(line) is { } activity)
                    hub.Publish(StreamEvent.Transient(
                        jobId, EventTypes.WorkerActivity, now,
                        System.Text.Json.JsonSerializer.SerializeToElement(activity, System.Text.Json.JsonSerializerOptions.Web),
                        jobId, LeadSubtaskId));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not publish a line of the lead");
            }
            return ValueTask.CompletedTask;
        };
    }

    /// <summary>
    /// The model family of a worker: the one its options name, else by the model it is configured to run, else its entry's.
    /// </summary>
    private string FamilyOf(string worker, CapatazOptions o) =>
        o.Workers.GetValueOrDefault(worker)?.ModelFamily is { Length: > 0 } family
            ? family
            : ModelFamilies.Of(catalog?.Get(worker) ?? WorkerDefaults.Resolve(worker, o), ConfiguredModel(worker, o));

    /// <summary>The model the options set for <paramref name="worker"/>; null when they set none.</summary>
    private static string? ConfiguredModel(string worker, CapatazOptions o) =>
        o.Workers.GetValueOrDefault(worker)?.Command?.Model
        ?? o.Antigravity.Profiles.GetValueOrDefault(worker)?.Model
        ?? o.AcpWorkers.GetValueOrDefault(worker)?.Model
        ?? (string.Equals(worker, "dsh", StringComparison.OrdinalIgnoreCase) ? o.Dsh.Model
            : string.Equals(worker, "claude", StringComparison.OrdinalIgnoreCase) ? o.ClaudeWorker.Model
            : string.Equals(worker, "opencode", StringComparison.OrdinalIgnoreCase) ? o.OpenCode.Models.FirstOrDefault()
            : null);

    /// <summary>
    /// The workers offered to the lead, with their quota and history. One that cannot run is left out. When Capataz chose
    /// them (the request named none), so is one that is not eligible or is close to its quota, and the routed one is
    /// listed first. None of these filters leaves the list empty.
    /// </summary>
    private async Task<(IReadOnlyList<string> Workers, string? Signals)> LeadWorkersAsync(JobCreated job, CancellationToken ct)
    {
        var current = RouteSignals.Empty;
        try
        {
            if (signals is not null)
                current = await signals.GetAsync(job.RepoPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the worker signals of {Repo}", job.RepoPath);
        }

        var router = options.Value.Router;
        var auto = job.Decision?.AutoWorkers == true;
        var workers = await EligibleWorkersAsync(job, auto, ct).ConfigureAwait(false);
        if (auto)
        {
            var within = workers.Where(w => !current.Quotas.Any(q =>
                string.Equals(q.Worker, w, StringComparison.OrdinalIgnoreCase) && q.PacedPercent >= router.EffectiveWarnAtPercent)).ToList();
            if (within.Count > 0)
                workers = within;
            if (catalog is not null)
            {
                var freeOnly = workers.Where(w => catalog.Get(w).Billing == WorkerBilling.Free).ToList();
                if (freeOnly.Count > 0)
                    workers = freeOnly;
            }
            workers = [.. workers.OrderBy(w => string.Equals(w, job.Decision!.Worker, StringComparison.OrdinalIgnoreCase) ? 0 : 1)];
        }

        var text = new StringBuilder();
        ClaudeRouter.AppendSignals(text, workers, auto, current, router.EffectiveWarnAtPercent);
        return (workers, text.Length == 0 ? null : text.ToString().Trim());
    }

    /// <summary>
    /// The job's workers the catalog accepts: quota and budget only remove one Capataz chose. When none would be left,
    /// the ones Capataz chose that can run and still have quota, else all; all too when the eligibility cannot be read.
    /// </summary>
    private async Task<IReadOnlyList<string>> EligibleWorkersAsync(JobCreated job, bool auto, CancellationToken ct)
    {
        if (catalog is null)
            return job.AllowedWorkers;
        try
        {
            var eligibility = await catalog.EligibleAsync(job.AllowedWorkers, job.ForceClaude, ct, job.PromptTokens).ConfigureAwait(false);
            var (eligible, excluded) = eligibility;
            var usable = job.AllowedWorkers.Where(w => auto
                ? eligible.Any(e => string.Equals(e.Name, w, StringComparison.OrdinalIgnoreCase))
                : !excluded.Any(x => string.Equals(x.Name, w, StringComparison.OrdinalIgnoreCase)
                    && WorkerExclusions.CannotRun(x.Reason))).ToList();
            return usable.Count > 0 ? usable : auto ? eligibility.Fallback(job.AllowedWorkers) : job.AllowedWorkers;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not check which workers are eligible for {Repo}", job.RepoPath);
            return job.AllowedWorkers;
        }
    }

    /// <summary>
    /// The base commit checked out for the lead, which only reads it: the repository's shared read-only worktree when it
    /// is free, else a throwaway checkout, else the repository itself.
    /// </summary>
    private async Task<LeadCheckout> LeadCheckoutAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        if (sharedWorktrees is not null)
        {
            try
            {
                if (await sharedWorktrees.TryAcquireAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false) is { } lease)
                    return new LeadCheckout(lease.Path, () => lease.DisposeAsync().AsTask());
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId}: the shared worktree could not be used; the lead gets its own checkout", jobId);
            }
        }

        var path = Path.Combine(paths.WorktreesDirectory, $"lead-{jobId[^Math.Min(8, jobId.Length)..]}");
        try
        {
            if (Directory.Exists(path))
                await worktrees.RemoveWorktreeAsync(job.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
            await worktrees.CreateDetachedWorktreeAsync(job.RepoPath, path, job.BaseCommit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the lead reads the repository as checked out", jobId);
            return new LeadCheckout(job.RepoPath, null);
        }

        return new LeadCheckout(path, async () =>
        {
            try
            {
                await worktrees.RemoveWorktreeAsync(job.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove the lead worktree {Path}", path);
            }
        });
    }

    private sealed class LeadCheckout(string path, Func<Task>? remove) : IAsyncDisposable
    {
        public string Directory => path;

        public async ValueTask DisposeAsync()
        {
            if (remove is not null)
                await remove().ConfigureAwait(false);
        }
    }

    private static JobCreated WithIssues(JobCreated job) =>
        job.Issues is null ? job : job with { Prompt = $"{job.Prompt}\n\n{job.Issues}" };

    /// <summary>
    /// The plan with the text of the issues each subtask cites appended to its description. A request may name no issue
    /// ("resolve the issues") and leave the lead to find them; without this the worker only gets the lead's paraphrase.
    /// Issues the request itself cites are already in the job prompt. The saved plan is not changed.
    /// </summary>
    private async Task<Plan> WithCitedIssuesAsync(JobCreated job, Plan plan, CancellationToken ct)
    {
        if (issueReader is null)
            return plan;

        var known = job.Issues is null ? [] : IssueReader.References(job.Prompt);
        var read = new Dictionary<string, string?>(StringComparer.Ordinal);
        var subtasks = new List<Subtask>(plan.Subtasks.Count);
        foreach (var subtask in plan.Subtasks)
        {
            var cited = IssueReader.References($"{subtask.Title}\n{subtask.Description}").Except(known).ToList();
            var key = string.Join(',', cited);
            if (!read.TryGetValue(key, out var block))
                read[key] = block = await issueReader.ReadAsync(job.RepoPath, cited, ct).ConfigureAwait(false);
            subtasks.Add(block is null ? subtask : subtask with { Description = $"{subtask.Description.Trim()}\n\n{block}" });
        }

        return plan with { Subtasks = subtasks };
    }

    /// <summary>One subtask with the text of the issues it cites, as the plan overload does.</summary>
    private async Task<Subtask> WithCitedIssuesAsync(JobCreated job, Subtask subtask, CancellationToken ct) =>
        (await WithCitedIssuesAsync(job, new Plan([subtask]), ct).ConfigureAwait(false)).Subtasks[0];

    /// <summary>The job's prompt followed by the earlier conversation, for the lead and the integration repair.</summary>
    private static string WithConversation(string prompt, string? context) =>
        string.IsNullOrWhiteSpace(context) ? prompt : $"{prompt}\n\n{SubtaskPrompt.ConversationBlock(context)}";

    /// <summary>
    /// True when every subtask, including those kept by a resume, succeeded without changing any file. With
    /// <paramref name="only"/>, only those subtasks are looked at.
    /// </summary>
    private async Task<bool> ChangedNothingAsync(string jobId, IReadOnlyCollection<string>? only = null)
    {
        var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        var subtasks = JobProjection.Fold(events, DateTimeOffset.UtcNow).Subtasks
            .Where(s => only is null || only.Contains(s.Id))
            .ToList();
        return subtasks.Count > 0 && subtasks.All(s => s.NoChanges);
    }

    /// <summary>
    /// Ends a race. When the contestants that finished changed nothing, the job ends as one that changed nothing.
    /// Otherwise the arbiter picks the winner, which alone is integrated, reusing the review the critic made of it.
    /// Without a winner the job fails without escalating and the branches stay for inspection.
    /// </summary>
    private async Task FinishRaceAsync(
        string jobId, JobCreated job, Plan plan, ScheduleResult result, string? context, CancellationToken ct, CancellationToken shutdown)
    {
        if (result.Completed.Count > 0 && await ChangedNothingAsync(jobId, result.Completed).ConfigureAwait(false))
        {
            await AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, result.Completed, result.Branches)).ConfigureAwait(false);
            return;
        }

        var originalPrompt = WithConversation(WithIssues(job).Prompt, context);
        var arbiter = new RaceArbiter(
            verifier, worktrees, store, options, critic, logger,
            tieJudge, new ReproChecker(worktrees, verifier, paths, logger), Random.Shared);
        var outcome = await arbiter.JudgeAsync(jobId, job, plan, result, originalPrompt, ct).ConfigureAwait(false);
        if (job.Duel && DuelPlanner.Result(outcome.Finished) is { } duel)
            await AppendAsync(jobId, JobEventTypes.DuelRecorded, duel).ConfigureAwait(false);
        if (outcome.WinnerId is not { } winnerId)
        {
            var summary = string.Join("; ", outcome.Finished.Entries.Select(e =>
                e.Detail is null ? $"{e.SubtaskId} ({e.Worker}): {e.Status}" : $"{e.SubtaskId} ({e.Worker}): {e.Status}, {e.Detail}"));
            await AppendAsync(jobId, JobEventTypes.JobFailed,
                new JobFailed($"race: nenhum competidor passou: {summary}", result.Completed, RaceStatuses.NoWinner, null, FailureCategoryClassifier.Classify($"race: nenhum competidor passou: {summary}"))).ConfigureAwait(false);
            return;
        }

        var winner = plan.Subtasks.First(s => s.Id == winnerId);
        var won = new ScheduleResult(true, false, [winnerId], [JobScheduler.BranchName(jobId, winnerId)], null);
        var verified = outcome is { WinnerVerification: { } v, WinnerCommit: { Length: > 0 } c } ? new VerifiedCommit(c, v) : null;
        await IntegrateAndFinishAsync(
            jobId, job, plan with { Subtasks = [winner] }, won, context, ct, shutdown, outcome.WinnerReview, verified).ConfigureAwait(false);
    }

    /// <summary>A test run of the job's test command already made on <paramref name="Commit"/>.</summary>
    private sealed record VerifiedCommit(string Commit, VerificationResult Result);

    /// <summary>What the critic said, or why it said nothing (<paramref name="Skipped"/>; the review is then an empty approval).</summary>
    private sealed record CriticPass(CriticReview Review, string? Skipped);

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

    /// <summary>The single-subtask plan used when the user skips the lead.</summary>
    private static Plan SyntheticPlan(JobCreated job)
    {
        var line = string.Join(' ', job.Prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var title = line.Length <= 80 ? line : line[..77].TrimEnd() + "...";
        return new Plan([
            new Subtask("main", title, job.Prompt, [], [],
                "The request is done and the build and tests pass.", job.AllowedWorkers[0]),
        ]);
    }

    /// <summary>
    /// Merges the completed subtask branches, repairs conflicts, verifies the result with the job's test command (repairing
    /// once) and writes the terminal event. Branches are never deleted.
    /// </summary>
    /// <param name="priorReview">A review the critic already made of the same diff (a race winner's); it is reused.</param>
    /// <param name="priorVerification">
    /// A run of the test command already made (a race winner's); reused when the integration commit is that same commit.
    /// </param>
    private async Task IntegrateAndFinishAsync(
        string jobId, JobCreated job, Plan plan, ScheduleResult result, string? context, CancellationToken ct, CancellationToken shutdown,
        CriticReview? priorReview = null, VerifiedCommit? priorVerification = null)
    {
        var originalPrompt = WithConversation(WithIssues(job).Prompt, context);
        var ordered = TopologicalBranches(jobId, plan, result.Completed);
        var workerOf = plan.Subtasks.ToDictionary(s => JobScheduler.BranchName(jobId, s.Id), s => s.Worker);
        var defaultWorker = plan.Subtasks.FirstOrDefault(s => result.Completed.Contains(s.Id))?.Worker ?? job.AllowedWorkers.FirstOrDefault() ?? "";

        var outcome = await integrator.IntegrateAsync(
            new IntegrationRequest(jobId, job.RepoPath, job.BaseRef, job.BaseCommit, ordered), ct).ConfigureAwait(false);
        if (outcome.Status == IntegrationStatus.Cancelled)
        {
            await AppendCancelledAsync(jobId, job.RepoPath, result.Completed, shutdown).ConfigureAwait(false);
            return;
        }

        var branch = outcome.Branch;
        var commit = outcome.Commit ?? job.BaseCommit;
        var repaired = false;
        while (outcome.Status == IntegrationStatus.Conflict)
        {
            var conflictBranch = outcome.ConflictBranch ?? throw new InvalidOperationException("The integration conflict has no branch.");
            var request = new RepairRequest(
                jobId, null, RepairKind.IntegrationConflict, job.RepoPath, branch, originalPrompt,
                workerOf.GetValueOrDefault(conflictBranch, defaultWorker), job.BuildCommand ?? "",
                [], [], outcome.ConflictFiles, conflictBranch);
            var repair = await repairEngine.RepairAsync(request, logger, ct).ConfigureAwait(false);
            if (!repair.Succeeded || repair.Commit is null)
            {
                await FailNeedsHumanAsync(jobId, job, result.Completed, $"merge of {conflictBranch} conflicted and could not be repaired", repair.LastOutput).ConfigureAwait(false);
                return;
            }

            await EnsureBranchAtAsync(job.RepoPath, branch, repair.Commit, ct).ConfigureAwait(false);
            repaired = true;
            var remaining = ordered.SkipWhile(b => b != conflictBranch).Skip(1).ToList();
            var next = await MergeRemainingAsync(jobId, job.RepoPath, branch, remaining, ct).ConfigureAwait(false);
            commit = next.Commit;
            outcome = new IntegrationOutcome(
                next.ConflictBranch is null ? IntegrationStatus.Merged : IntegrationStatus.Conflict,
                branch, commit, next.ConflictBranch, next.ConflictFiles);
        }

        if (repaired)
            await AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit)).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(job.TestCommand))
        {
            var testCommand = job.TestCommand!;
            // A skipped test or a removed assertion goes to repair; an existing test the workers changed is verified as it
            // was in the base.
            var (overlay, tamper) = await GuardTestsAsync(jobId, job, commit, ct).ConfigureAwait(false);
            // The race winner's tip, integrated as is, was already tested with this command: without an overlay.
            var verifyCommand = testCommand;
            VerificationResult? verification = null;
            if (tamper is null)
            {
                if (priorVerification is { Result.Passed: true } prior
                    && overlay is null
                    && string.Equals(prior.Commit, commit, StringComparison.OrdinalIgnoreCase))
                {
                    verification = await verifier.ReuseAsync(jobId, commit, testCommand, prior.Result).ConfigureAwait(false);
                }
                else
                {
                    var (focusedResult, focusedCommand) = await verifier.VerifyWithCommandAsync(
                        jobId, job.RepoPath, commit, testCommand, ct, overlay, job.BaseCommit).ConfigureAwait(false);
                    verification = focusedResult;
                    verifyCommand = focusedCommand;
                }
            }
            if (verification?.Cancelled == true || ct.IsCancellationRequested)
            {
                await AppendCancelledAsync(jobId, job.RepoPath, result.Completed, shutdown).ConfigureAwait(false);
                return;
            }

            if (tamper is not null || verification is { Passed: false })
            {
                IReadOnlyList<string> failureTail = tamper is not null ? [tamper] : verification!.OutputTail;
                var request = new RepairRequest(
                    jobId, null, RepairKind.IntegrationTest, job.RepoPath, branch, originalPrompt, defaultWorker, verifyCommand,
                    [], failureTail, [], null, BaseCommit: job.BaseCommit);
                var repair = await repairEngine.RepairAsync(request, logger, ct).ConfigureAwait(false);
                if (!repair.Succeeded || repair.Commit is null)
                {
                    await FailNeedsHumanAsync(jobId, job, result.Completed, "integration tests failed and could not be repaired",
                        repair.LastOutput.Count > 0 ? repair.LastOutput : failureTail).ConfigureAwait(false);
                    return;
                }

                await EnsureBranchAtAsync(job.RepoPath, branch, repair.Commit, ct).ConfigureAwait(false);
                var preRepair = commit;
                commit = repair.Commit;
                // A successful repair is one whose commit passed this same command in the repair engine: not run again.
                await verifier.ReuseAsync(jobId, commit, testCommand, Passed(repair.LastOutput)).ConfigureAwait(false);

                // A green repair can be a false green: it may have undone the worker's change in production code.
                var undone = await UndoneProductionFilesAsync(job, preRepair, commit, ct).ConfigureAwait(false);
                if (undone.Count > 0)
                {
                    await FailNeedsHumanAsync(jobId, job, result.Completed,
                        $"o reparo desfez a mudança do worker em {string.Join(", ", undone)}", repair.LastOutput).ConfigureAwait(false);
                    return;
                }

                // The repair engine verified its commit with the tests it restored from the base; the final commit may need that too.
                overlay = await FinalOverlayAsync(job, commit, ct).ConfigureAwait(false);
            }

            // Whatever was accepted with restored tests must also hold with the branch's own tests.
            if (overlay is not null)
            {
                var ownCommand = OwnTestCommand(testCommand, overlay);
                var own = await verifier.VerifyAsync(jobId, job.RepoPath, commit, ownCommand, ct, overlay: null, baseCommit: job.BaseCommit).ConfigureAwait(false);
                if (own.Cancelled || ct.IsCancellationRequested)
                {
                    await AppendCancelledAsync(jobId, job.RepoPath, result.Completed, shutdown).ConfigureAwait(false);
                    return;
                }

                if (!own.Passed)
                {
                    await FailNeedsHumanAsync(jobId, job, result.Completed,
                        "a branch falha nos próprios testes (os testes restaurados pela proteção passaram)", own.OutputTail).ConfigureAwait(false);
                    return;
                }
            }
        }

        var o = options.Value;
        var reviewOn = priorReview is not null || (critic is not null && (job.Review || o.Critic.Enabled));
        // A bug fix is expected to bring a test that fails without the fix. It only holds the auto-merge, never fails the job.
        var reproTask = job.ReproTest && !string.IsNullOrWhiteSpace(job.TestCommand)
            ? ReproAsync(jobId, job, commit, ct)
            : Task.FromResult<string?>(null);
        if (o.Critic.AutoRepairBlocking)
        {
            // The critic may change the commit with a repair: the repro check runs first, on the tested commit.
            await reproTask.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                await AppendCancelledAsync(jobId, job.RepoPath, result.Completed, shutdown).ConfigureAwait(false);
                return;
            }
        }
        // Otherwise both only read the integrated commit and run at once.
        var criticTask = reviewOn
            ? ReviewAsync(jobId, job, branch, originalPrompt, defaultWorker, ct, priorReview)
            : Task.FromResult<CriticPass?>(null);
        await Task.WhenAll(reproTask, criticTask).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            await AppendCancelledAsync(jobId, job.RepoPath, result.Completed, shutdown).ConfigureAwait(false);
            return;
        }
        var reproHeld = reproTask.Result;
        var pass = criticTask.Result;

        var reviewHeld = pass is { Skipped: null, Review.Approved: false };
        if (reviewHeld && o.Critic.AutoRepairBlocking)
        {
            var criticRepair = await RepairForCriticAsync(jobId, job, branch, originalPrompt, defaultWorker, pass!.Review, ct).ConfigureAwait(false);
            if (criticRepair is not null)
            {
                commit = criticRepair.Commit!;
                // The repair engine ran the test command on its commit; the critic then looks once more. Both passing
                // releases the auto-merge.
                if (!string.IsNullOrWhiteSpace(job.TestCommand))
                    await verifier.ReuseAsync(jobId, commit, job.TestCommand!, Passed(criticRepair.LastOutput)).ConfigureAwait(false);
                var second = await ReviewAsync(jobId, job, branch, originalPrompt, defaultWorker, ct).ConfigureAwait(false);
                reviewHeld = second is not { Skipped: null, Review.Approved: true };
            }
        }

        var reasons = new[]
        {
            reviewHeld ? "the review found problems" : null,
            reproHeld,
        }.Where(r => r is not null).ToList();
        var held = reasons.Count == 0 ? null : string.Join("; ", reasons);
        await AutoMergeAsync(jobId, job, branch, result.Completed, held, ct).ConfigureAwait(false);

        await AppendAsync(jobId, JobEventTypes.JobCompleted,
            new JobCompleted(false, result.Completed, result.Branches, branch, commit)).ConfigureAwait(false);
    }

    /// <summary>The predicate that tells which paths of the repository are tests (its own patterns, else the defaults).</summary>
    private static Func<string, bool> TestMatcher(string repoPath)
    {
        try
        {
            return TestFilePatterns.Matcher(RepoConfig.Load(repoPath)?.TestFilePatterns);
        }
        catch (InvalidDataException)
        {
            return TestFilePatterns.Matcher(null);
        }
    }

    /// <summary>
    /// Looks at what the job changed in its tests (job base to <paramref name="commit"/>). Returns the overlay that brings
    /// the existing tests back to the base for the verification, and the reason when a test was switched off or lost an
    /// assertion. Writes tests.guarded when it finds anything; a failure of the inspection only turns the guard off.
    /// </summary>
    private async Task<(TestOverlay? Overlay, string? Tamper)> GuardTestsAsync(
        string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var o = options.Value;
        // CI files and orphan lockfiles are flagged like a tampered test. The lockfiles the dependency sync wrote always
        // come with a changed manifest, so they pass.
        var protect = ProtectedFiles.For(o.ProtectedFiles, job.Prompt);
        if (!o.TestGuard && protect is null)
            return (null, null);
        try
        {
            var report = await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.BaseCommit, commit, o.TestGuard ? TestMatcher(job.RepoPath) : _ => false, ct, protect)
                .ConfigureAwait(false);
            var overlay = report.Overlay(job.BaseCommit);
            if (overlay is null && !report.Tampered)
                return (null, null);

            await AppendAsync(jobId, EventTypes.TestsGuarded,
                new TestsGuarded(overlay?.RestorePaths ?? [], [.. report.Findings.Select(f => $"{f.File}: {f.Kind}")])).ConfigureAwait(false);
            return (overlay, report.Tampered ? TestGuard.Describe(report) : null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the test guard could not inspect the integration", jobId);
            return (null, null);
        }
    }

    /// <summary>
    /// The overlay that bringing the existing tests back to the base needs on <paramref name="commit"/>, or null (also when the
    /// inspection fails). Writes no event.
    /// </summary>
    private async Task<TestOverlay?> FinalOverlayAsync(JobCreated job, string commit, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.TestGuard)
            return null;
        try
        {
            var report = await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.BaseCommit, commit, TestMatcher(job.RepoPath), ct).ConfigureAwait(false);
            return report.Overlay(job.BaseCommit);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The test guard could not inspect the repaired commit {Commit}", commit);
            return null;
        }
    }

    public static string OwnTestCommand(string testCommand, TestOverlay overlay)
    {
        var trimmed = testCommand.Trim();
        if (!JobVerifier.IsPlainDotnetCommand(trimmed)
            || !trimmed.StartsWith("dotnet test", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("--filter", StringComparison.OrdinalIgnoreCase))
            return testCommand;

        var csFiles = new List<string>();
        foreach (var path in overlay.RestorePaths)
        {
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                csFiles.Add(path);
            else if (!path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase))
                return testCommand;
        }

        if (csFiles.Count == 0)
            return testCommand;

        var stems = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in csFiles)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(stem)
                || (!stem.EndsWith("Test", StringComparison.Ordinal) && !stem.EndsWith("Tests", StringComparison.Ordinal))
                || stem.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                return testCommand;
            if (seen.Add(stem))
                stems.Add(stem);
        }

        var filter = string.Join('|', stems.Select(s => $"FullyQualifiedName~{s}"));
        return $"{trimmed} --filter \"{filter}\"";
    }

    /// <summary>
    /// The production (non-test) files the workers changed up to <paramref name="beforeRepair"/> that the repair brought back
    /// to the job's base. Empty when there are none or the comparison fails.
    /// </summary>
    private async Task<IReadOnlyList<string>> UndoneProductionFilesAsync(
        JobCreated job, string beforeRepair, string afterRepair, CancellationToken ct)
    {
        try
        {
            var isTest = TestMatcher(job.RepoPath);
            var before = ChangedPaths(await worktrees.DiffNameStatusAsync(job.RepoPath, job.BaseCommit, beforeRepair, ct).ConfigureAwait(false));
            var after = ChangedPaths(await worktrees.DiffNameStatusAsync(job.RepoPath, job.BaseCommit, afterRepair, ct).ConfigureAwait(false));
            return [.. before.Where(p => !isTest(p) && !after.Contains(p)).Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not compare the repair with the commit it started from");
            return [];
        }
    }

    /// <summary>The paths of a <c>git diff --name-status</c> output (the new path of a rename).</summary>
    private static HashSet<string> ChangedPaths(string nameStatus) =>
        [.. nameStatus.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t')[^1].Replace('\\', '/'))];

    /// <summary>The existing tests the branch modified or deleted since the job's base, for the critic; null when there are none.</summary>
    private async Task<IReadOnlyList<string>?> ModifiedTestsAsync(JobCreated job, string branch, CancellationToken ct)
    {
        if (!options.Value.TestGuard)
            return null;
        try
        {
            var report = await TestGuard.InspectAsync(
                worktrees, job.RepoPath, job.BaseCommit, branch, TestMatcher(job.RepoPath), ct).ConfigureAwait(false);
            return report.TouchesExistingTests ? [.. report.ModifiedTests, .. report.DeletedTests] : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not list the tests that branch {Branch} modified", branch);
            return null;
        }
    }

    /// <summary>A passed run of the test command made elsewhere (by the repair engine), with its last output.</summary>
    private static VerificationResult Passed(IReadOnlyList<string> outputTail) =>
        new(true, 0, false, false, TimeSpan.Zero, outputTail);

    /// <summary>
    /// Checks the repro and writes job.repro; returns why it holds the auto-merge, or null. Writes nothing once the job is
    /// cancelled (the caller ends it).
    /// </summary>
    private async Task<string?> ReproAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        var repro = await CheckReproAsync(jobId, job, commit, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return null;
        await AppendAsync(jobId, JobEventTypes.JobRepro, repro).ConfigureAwait(false);
        return repro.Outcome switch
        {
            ReproOutcomes.NotReproduced => "os testes novos passam sem a correção",
            ReproOutcomes.NoTests => "nenhum teste de reprodução foi escrito",
            ReproOutcomes.Error => "a checagem de reprodução não rodou",
            ReproOutcomes.CompileError when options.Value.Repro.HoldOnCompileError => "os testes novos não compilam sem a correção",
            _ => null,
        };
    }

    /// <summary>
    /// Runs the repro check on the integrated commit. A failure of the check itself is an <see cref="ReproOutcomes.Error"/>
    /// outcome; only a cancellation is rethrown by the caller's token (the outcome is then ignored).
    /// </summary>
    private async Task<ReproChecked> CheckReproAsync(string jobId, JobCreated job, string commit, CancellationToken ct)
    {
        try
        {
            var patterns = RepoConfig.Load(job.RepoPath)?.TestFilePatterns;
            var checker = new ReproChecker(worktrees, verifier, paths, logger);
            return await checker.CheckAsync(
                jobId, job.RepoPath, job.BaseCommit, commit, job.TestCommand!, job.BuildCommand,
                TestFilePatterns.Matcher(patterns), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the repro check failed", jobId);
            return new ReproChecked(ReproOutcomes.Error, [], null, [], $"The repro check failed: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return new ReproChecked(ReproOutcomes.Error, [], null, [], "The repro check was cancelled.");
        }
    }

    /// <summary>
    /// For a project that turned it on, merges the branch of a job that was tested and finished everything it was asked;
    /// anything else is left for the user, with the reason recorded. A failed merge never fails the job. Only the
    /// <paramref name="completed"/> subtasks count (a race's losers are not part of the delivery).
    /// </summary>
    private async Task AutoMergeAsync(
        string jobId, JobCreated job, string branch, IReadOnlyList<string> completed, string? held, CancellationToken ct)
    {
        // A run of a paired set is a measurement: its branch is never merged on its own.
        if (merger is null || projects is null || job.Paired is not null)
            return;

        JobAutoMerged outcome;
        try
        {
            if (!await projects.GetAutoMergeAsync(job.RepoPath, ct).ConfigureAwait(false))
                return;

            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var subtasks = JobProjection.Fold(events, DateTimeOffset.UtcNow).Subtasks
                .Where(s => completed.Contains(s.Id))
                .ToList();
            held = string.IsNullOrWhiteSpace(job.TestCommand) ? "nothing was tested"
                : subtasks.Any(s => s.Partial is not null) ? "the delivery is partial"
                : subtasks.Any(s => s.Warning == WorkerFailures.StepLimitWarning) ? "a worker hit the step limit"
                : held;
            if (held is not null)
                outcome = new JobAutoMerged(MergeStatuses.Skipped, branch, null, $"Not merged: {held}.");
            else
            {
                var merge = await merger.MergeAsync(job.RepoPath, branch, jobId, ct, job.BaseCommit).ConfigureAwait(false);
                outcome = new JobAutoMerged(merge.Status, branch, merge.Commit, merge.Message);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the automatic merge failed", jobId);
            outcome = new JobAutoMerged(MergeStatuses.Skipped, branch, null, $"Not merged: {ex.Message}");
        }
        await AppendAsync(jobId, JobEventTypes.JobAutoMerge, outcome).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the critic for a review of the branch's diff and writes critic.started and critic.finished. critic.finished is
    /// always written once started: when the critic gives no review or fails, with an empty approval and the reason in
    /// Skipped. Null without a critic.
    /// </summary>
    /// <param name="priorReview">
    /// A review already made of the same diff: it is recorded and acted on without asking the critic again.
    /// </param>
    private async Task<CriticPass?> ReviewAsync(
        string jobId, JobCreated job, string branch, string originalPrompt, string defaultWorker, CancellationToken ct,
        CriticReview? priorReview = null)
    {
        if (priorReview is not null)
        {
            await AppendAsync(jobId, JobEventTypes.CriticFinished, new CriticFinished(priorReview)).ConfigureAwait(false);
            return new CriticPass(priorReview, null);
        }
        if (critic is null)
            return null;

        var o = options.Value;
        var provider = DiffCritic.ChooseProvider(defaultWorker, o.Critic, w => FamilyOf(w, o));
        await AppendAsync(jobId, JobEventTypes.CriticStarted, new CriticStarted(provider, o.Critic.Model)).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        CriticReview? review;
        string? skipped;
        try
        {
            var diff = await worktrees.DiffAsync(job.RepoPath, job.BaseCommit, branch, ct).ConfigureAwait(false);
            var modifiedTests = await ModifiedTestsAsync(job, branch, ct).ConfigureAwait(false);
            review = await critic.ReviewAsync(
                new CriticRequest(job.RepoPath, originalPrompt, diff, defaultWorker, branch, modifiedTests), ct).ConfigureAwait(false);
            skipped = review is null ? "the critic gave no review" : null;
        }
        catch (Exception ex)
        {
            var cancelled = ct.IsCancellationRequested;
            if (!cancelled)
                logger.LogWarning(ex, "Job {JobId}: the critic could not review the diff", jobId);
            var empty = new CriticReview(true, "", [], provider, watch.ElapsedMilliseconds);
            var reason = cancelled ? "cancelled" : $"the critic failed: {ex.Message}";
            await AppendAsync(jobId, JobEventTypes.CriticFinished, new CriticFinished(empty, reason)).ConfigureAwait(false);
            if (cancelled)
                throw;
            return new CriticPass(empty, reason);
        }

        review ??= new CriticReview(true, "", [], provider, watch.ElapsedMilliseconds);
        await AppendAsync(jobId, JobEventTypes.CriticFinished, new CriticFinished(review, skipped)).ConfigureAwait(false);
        return new CriticPass(review, skipped);
    }

    /// <summary>
    /// Asks the repair engine to fix the critic's blocking findings on the branch. Returns the successful outcome (its commit
    /// is the branch's new tip, already tested with the job's test command by the engine), or null.
    /// </summary>
    private async Task<RepairOutcome?> RepairForCriticAsync(
        string jobId, JobCreated job, string branch, string originalPrompt, string defaultWorker, CriticReview review, CancellationToken ct)
    {
        var blocking = review.Findings
            .Where(f => string.Equals(f.Severity, "blocking", StringComparison.OrdinalIgnoreCase))
            .Select(f => $"[{f.Severity}] {(string.IsNullOrEmpty(f.File) ? "" : f.File + ": ")}{f.Message}")
            .ToList();
        if (blocking.Count == 0)
            blocking.Add(review.Summary);

        var repair = await repairEngine.RepairAsync(
            new RepairRequest(
                jobId, null, RepairKind.CriticFeedback, job.RepoPath, branch, originalPrompt, defaultWorker,
                job.TestCommand ?? "", [], blocking, [], null, BaseCommit: job.BaseCommit),
            logger, ct).ConfigureAwait(false);
        if (!repair.Succeeded || repair.Commit is null)
            return null;
        await EnsureBranchAtAsync(job.RepoPath, branch, repair.Commit, ct).ConfigureAwait(false);
        return repair;
    }

    /// <summary>The repair engine commits on the integration branch itself; this guards the contract.</summary>
    private async Task EnsureBranchAtAsync(string repo, string branch, string commit, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{branch}", ct).ConfigureAwait(false);
        if (!string.Equals(tip, commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The repair commit {commit} is not the tip of {branch}.");
    }

    private async Task FailNeedsHumanAsync(
        string jobId, JobCreated job, IReadOnlyList<string> completed, string detail, IReadOnlyList<string> lastOutput)
    {
        logger.LogWarning("Job {JobId} needs a human: {Detail}", jobId, detail);
        await EscalateAsync(jobId, job, detail, lastOutput).ConfigureAwait(false);
        await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(NeedsHuman, completed, NeedsHuman, lastOutput, FailureCategoryClassifier.Classify(detail))).ConfigureAwait(false);
    }

    /// <summary>
    /// A job that skipped the plan and failed gets one planned retry as a new job. The job.escalated event is written
    /// before the terminal job.failed, so whoever reads the finished job already sees where it went.
    /// </summary>
    private async Task EscalateAsync(string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput)
    {
        if (escalator is null || job.Question || !job.SkipPlan || !job.EscalateOnFailure || !options.Value.Lead.EscalateSkipPlanFailures)
            return;

        try
        {
            var newJobId = await escalator.EscalateAsync(
                jobId, job, reason, [.. lastOutput.TakeLast(EscalationOutputLines)], CancellationToken.None).ConfigureAwait(false);
            if (newJobId is not null)
                await AppendAsync(jobId, JobEventTypes.JobEscalated, new JobEscalated(newJobId, reason)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} could not be escalated", jobId);
        }
    }

    private sealed record ContinueResult(string Commit, string? ConflictBranch, IReadOnlyList<string> ConflictFiles);

    /// <summary>Merges the remaining branches onto the (repaired) integration branch; stops, uncommitted, at the first conflict.</summary>
    private async Task<ContinueResult> MergeRemainingAsync(
        string jobId, string repo, string branch, IReadOnlyList<string> remaining, CancellationToken ct)
    {
        var tip = await worktrees.ResolveCommitAsync(repo, $"refs/heads/{branch}", ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The integration branch {branch} does not exist.");
        if (remaining.Count == 0)
            return new ContinueResult(tip, null, []);

        var path = Path.Combine(paths.WorktreesDirectory, $"integ2-{jobId[^Math.Min(8, jobId.Length)..]}");
        if (Directory.Exists(path))
            await worktrees.RemoveWorktreeAsync(repo, path, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateWorktreeOnBranchAsync(repo, path, branch, ct).ConfigureAwait(false);
        try
        {
            var head = tip;
            foreach (var merge in remaining)
            {
                ct.ThrowIfCancellationRequested();
                var conflicts = await worktrees.StartMergeAsync(path, merge, ct).ConfigureAwait(false);
                if (conflicts.Count > 0)
                {
                    await AppendAsync(jobId, JobEventTypes.IntegrationConflict, new IntegrationConflict(merge, conflicts)).ConfigureAwait(false);
                    return new ContinueResult(head, merge, conflicts);
                }
                head = await worktrees.CommitMergeAsync(path, $"Merge {merge} into {branch}", ct).ConfigureAwait(false);
            }
            return new ContinueResult(head, null, []);
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(repo, path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Branches of the completed subtasks in dependency order (ties follow the plan's order).</summary>
    private static List<string> TopologicalBranches(string jobId, Plan plan, IReadOnlyList<string> completed)
    {
        var remaining = plan.Subtasks.Where(s => completed.Contains(s.Id)).ToList();
        var done = new HashSet<string>();
        var result = new List<string>();
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(s => s.DependsOn.All(d => done.Contains(d) || !completed.Contains(d))).ToList();
            if (ready.Count == 0)
                throw new InvalidOperationException("The plan has a dependency cycle.");
            foreach (var s in ready)
            {
                result.Add(JobScheduler.BranchName(jobId, s.Id));
                done.Add(s.Id);
                remaining.Remove(s);
            }
        }
        return result;
    }

    /// <summary>
    /// A job the user cancelled leaves no integration branch behind (a cancelled job may never be resumed); the completed
    /// subtask branches stay for a resume. A job stopped by the shutdown keeps it: the resume deletes it.
    /// </summary>
    private async Task AppendCancelledAsync(string jobId, string repo, IReadOnlyList<string> completed, CancellationToken shutdown)
    {
        if (shutdown.IsCancellationRequested)
        {
            await AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(ShutdownReason, completed, null, null, FailureCategoryClassifier.Classify(ShutdownReason))).ConfigureAwait(false);
            return;
        }

        await DeleteIntegrationBranchAsync(jobId, repo).ConfigureAwait(false);
        await AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled(CancelledReason, completed)).ConfigureAwait(false);
    }

    /// <summary>A failed cleanup is logged and does not change the job's result.</summary>
    private async Task DeleteIntegrationBranchAsync(string jobId, string repo)
    {
        var branch = JobIntegrator.BranchName(jobId);
        try
        {
            if (await worktrees.BranchExistsAsync(repo, branch, CancellationToken.None).ConfigureAwait(false))
                await worktrees.DeleteBranchAsync(repo, branch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} could not delete the branch {Branch}", jobId, branch);
        }
    }

    // Job events are written even when the job is being cancelled.
    private Task AppendAsync<T>(string jobId, string type, T payload)
    {
        CapatazTelemetry.Record(type, payload);
        return AppendCoreAsync(jobId, type, payload);
    }

    private Task AppendCoreAsync<T>(string jobId, string type, T payload) =>
        store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);
}
