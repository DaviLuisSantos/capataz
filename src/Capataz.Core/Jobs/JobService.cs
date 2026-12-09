using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

using Capataz.Core.Projects;

namespace Capataz.Core.Jobs;

public sealed class JobValidationException(IDictionary<string, string[]> errors)
    : Exception("The job request is invalid.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

public enum JobDiffStatus { Ok, NotFound, NotFinished, NoIntegration }

public sealed record JobDiff(JobDiffStatus Status, string? Diff);

public enum JobResumeStatus { Resumed, NotFound, NotResumable, AlreadyRunning }

/// <param name="Reused">Subtasks kept from before the interruption.</param>
/// <param name="Detail">Why the job cannot be resumed.</param>
public sealed record JobResumeResult(JobResumeStatus Status, IReadOnlyList<string> Reused, string? Detail = null);

public enum JobExecutePlanStatus { Started, NotFound, NotPlanned, AlreadyRunning }

/// <param name="Detail">Why the job plan cannot be executed.</param>
public sealed record JobExecutePlanResult(JobExecutePlanStatus Status, string? Detail = null);

public enum JobDiscardStatus { Ok, NotFound, NotFinished }

public sealed record JobDiscardResult(JobDiscardStatus Status, IReadOnlyList<string> Deleted);

/// <summary>Application service behind the /jobs API.</summary>
public sealed class JobService(
    IEventStore store,
    WorktreeManager worktrees,
    WorkerRegistry workers,
    IWorkerCatalog catalog,
    JobRunnerHost host,
    IOptions<CapatazOptions>? options = null,
    IRouter? router = null,
    RemoteChecker? remote = null,
    IssueReader? issueReader = null,
    IRouteSignals? signals = null,
    ProjectStore? projects = null,
    BanditAdvisor? bandit = null)
{
    private const string AdvisorShadow = "shadow";
    private const string AdvisorHybrid = "hybrid";
    private const string AdvisorOn = "on";
    private const string AdvisorBandit = "bandit";

    /// <summary>The reason of a decision made only of what the request asked for.</summary>
    internal const string ExplicitRequestReason = "explicit request";

    /// <summary>The planned workers when the catalog has none that may be part of a plan.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedWorkers = ["dsh", "codex"];

    /// <summary>
    /// What a planned job gets when the request names no worker: every registered worker that may be part of a plan,
    /// the cheapest first.
    /// </summary>
    public IReadOnlyList<string> DefaultWorkers =>
        catalog.All.Where(e => !e.Direct).Select(e => e.Name).ToList() is { Count: > 0 } names ? names : DefaultAllowedWorkers;

    public async Task<JobState> CreateAsync(CreateJobRequest request, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        if (string.IsNullOrWhiteSpace(request.Prompt))
            Error("prompt", "A prompt is required.");
        // The test command is optional: without one the job skips the final verification and ends "completed, unverified".

        var settings = options?.Value ?? new CapatazOptions();
        var planOnly = request.PlanOnly ?? false;
        if (planOnly && request.Question == true)
            Error("question", "A question cannot be plan-only.");

        // A race runs the whole request on several model families at once: it only makes sense for a change that is
        // planned by nobody and has no model chosen.
        var race = request.Race;
        if (race is { } contestants)
        {
            var max = settings.Race.MaxContestants;
            if (contestants < 2 || contestants > max)
                Error("race", $"race must be between 2 and {max}.");
            else if (planOnly)
                Error("race", "A race cannot be plan-only.");
            else if (request.Question == true)
                Error("race", "A race cannot be a question.");
            else if (request.SkipPlan == false)
                Error("race", "A race does not plan: it cannot be combined with a plan.");
            else if (!string.IsNullOrWhiteSpace(request.Model))
                Error("race", "A race chooses its own models: it cannot be combined with a model.");
        }
        var racing = race is not null;

        // A continuation starts from the integration branch of a finished job and inherits its repo, commands and workers.
        // A finished question, or a job that changed no file, has no integration branch: only its repo (and the base it
        // continued from) carries over.
        JobState? previous = null;
        if (!string.IsNullOrWhiteSpace(request.ContinuesFrom))
        {
            var id = request.ContinuesFrom.Trim();
            previous = await GetAsync(id, ct).ConfigureAwait(false);
            if (previous is null)
                Error("continuesFrom", $"No job with id '{id}'.");
            else if (previous.Status != JobStatus.Completed && previous.Status != JobStatus.Planned)
                Error("continuesFrom", $"Job '{id}' did not complete, so it cannot be continued.");
            else if (!ChangedNoFile(previous) && (previous.IntegrationBranch is null || previous.IntegrationCommit is null))
                Error("continuesFrom", $"Job '{id}' has no integration branch to continue from.");
            else if (CarriedBranch(previous) is { } carried
                && !await worktrees.BranchExistsAsync(previous.RepoPath, carried, ct).ConfigureAwait(false))
                Error("continuesFrom", $"The integration branch of job '{id}' no longer exists.");
            if (errors.ContainsKey("continuesFrom"))
                previous = null;
        }

        // Workers named by the request, or inherited from the continued job. A routed choice is never inherited: the
        // continuation is routed again.
        var given = request.AllowedWorkers is { Count: > 0 } requested ? requested
            : previous is not null && !ChangedNoFile(previous) && previous.Decision?.AutoWorkers != true ? previous.AllowedWorkers
            : null;
        List<string> allowed = given is null ? [] : ResolveWorkers(given, Error);

        string? repoRoot = null;
        string? baseCommit = null;
        var baseRef = string.IsNullOrWhiteSpace(request.BaseRef) ? "HEAD" : request.BaseRef.Trim();
        var repoPath = previous?.RepoPath ?? request.RepoPath;
        if (previous is not null && !ChangedNoFile(previous))
        {
            repoRoot = previous.RepoPath;
            baseRef = previous.IntegrationBranch!;
            baseCommit = previous.IntegrationCommit!;
        }
        else if (previous is { ContinuesFrom: not null } && previous.BaseRef != "HEAD")
        {
            // A question (or a job without changes) that continued another job: the next job starts where it started.
            repoRoot = previous.RepoPath;
            baseRef = previous.BaseRef;
            baseCommit = previous.BaseCommit;
        }
        else if (previous is null && !string.IsNullOrWhiteSpace(request.ContinuesFrom))
        {
            // The continuation was rejected above; there is nothing more to validate.
        }
        else if (string.IsNullOrWhiteSpace(repoPath))
            Error("repoPath", "repoPath is required.");
        else if (!Path.IsPathFullyQualified(repoPath))
            Error("repoPath", "repoPath must be an absolute path.");
        else
        {
            repoRoot = await worktrees.GetRepositoryRootAsync(repoPath, ct).ConfigureAwait(false);
            if (repoRoot is null)
                Error("repoPath", $"'{repoPath}' is not a git repository.");
            else
            {
                baseCommit = await worktrees.ResolveCommitAsync(repoRoot, baseRef, ct).ConfigureAwait(false);
                if (baseCommit is null)
                    Error("baseRef", $"'{baseRef}' does not resolve to a commit in {repoRoot}.");
            }
        }

        if (errors.Count > 0)
            throw new JobValidationException(errors);

        // Pull and push are done by the server itself: no router, lead or worker. Like a question, such a job leaves
        // nothing to build on; the commands are kept to verify what gets pushed.
        if (settings.GitSync && !planOnly && request.Question != true
            && GitSyncRequest.Parse(request.Prompt) is { } sync)
        {
            var head = await worktrees.ResolveCommitAsync(repoRoot!, "HEAD", ct).ConfigureAwait(false);
            return await CreateFromAsync(new JobCreated(
                repoRoot!,
                request.Prompt!,
                string.IsNullOrWhiteSpace(request.TestCommand) ? previous?.TestCommand : request.TestCommand.Trim(),
                string.IsNullOrWhiteSpace(request.BuildCommand) ? previous?.BuildCommand : request.BuildCommand.Trim(),
                allowed.Count > 0 ? allowed : DefaultWorkers,
                "HEAD",
                head ?? baseCommit!,
                PlanOnly: false,
                SkipPlan: true,
                ContinuesFrom: previous?.Id,
                Question: true,
                GitSync: sync.Operation), ct).ConfigureAwait(false);
        }

        // What the earlier jobs of the thread said: the router reads it, and the job records whether it had to be cut.
        var conversation = await ConversationBuilder.BuildAsync(
            store, previous?.Id, settings.ContextMaxChars, ct).ConfigureAwait(false);
        // Only a warning recorded on the job: it never stops it.
        var behind = remote is null ? null : await remote.CheckAsync(repoRoot!, ct).ConfigureAwait(false);

        // The issues the request cites (or, for a follow-up that cites none, the previous request): not every worker can
        // reach GitHub.
        var cited = IssueReader.References(request.Prompt);
        if (cited.Count == 0)
            cited = IssueReader.References(previous?.Prompt);
        var issues = issueReader is null ? null : await issueReader.ReadAsync(repoRoot!, cited, ct).ConfigureAwait(false);

        // How big the first prompt is: a worker whose context window cannot hold it is not offered, unless the request
        // named the workers.
        var promptTokens = TokenEstimator.ForJob(
            request.Prompt!, conversation?.Text, issues, request.Question == true ? settings.Lead.RepoMapMaxChars : 0,
            settings.ContextRouting);
        int? routingTokens = given is null ? promptTokens : null;

        // The contestants: one worker per model family, the cheapest families first. Only workers named by the request
        // limit the pool (a continuation does not inherit them). No router, advisor or bandit has a say.
        if (race is { } size)
        {
            IReadOnlyList<string> pool = request.AllowedWorkers is { Count: > 0 } ? allowed : [.. catalog.All.Select(e => e.Name)];
            var (eligible, _) = await catalog.EligibleAsync(pool, request.ForceClaude ?? false, ct, promptTokens)
                .ConfigureAwait(false);
            var picks = RaceRoster.Pick(eligible, size);
            if (picks is null)
            {
                var listed = eligible.Count == 0 ? "nenhum" : string.Join(", ", eligible.Select(e => e.Name));
                Error("race", $"--race {size} precisa de {size} workers de famílias diferentes; elegíveis: {listed}.");
                throw new JobValidationException(errors);
            }
            allowed = [.. picks.Select(e => e.Name)];
        }

        // The rule advisor costs no call. In shadow it is only recorded; in hybrid it decides high-confidence prompts; when on, it takes the router's place.
        // "bandit" decides question and plan as hybrid does, and then the bandit picks worker and model.
        var advisorMode = settings.Router.Advisor?.Trim();
        var advisorOn = string.Equals(advisorMode, AdvisorOn, StringComparison.OrdinalIgnoreCase);
        var advisorBandit = string.Equals(advisorMode, AdvisorBandit, StringComparison.OrdinalIgnoreCase);
        var advisorHybrid = advisorBandit || string.Equals(advisorMode, AdvisorHybrid, StringComparison.OrdinalIgnoreCase);
        // Carrying out an earlier plan has several steps: unless the request says otherwise, the lead splits it. A request
        // that names only direct workers cannot be planned.
        var executesPlan = !planOnly && !racing && request.SkipPlan is null && request.Question != true && previous is not null
            && (given is null || allowed.Any(name => !catalog.Get(name).Direct))
            && PlanExecutionRequest.Matches(request.Prompt!, previous.Prompt);
        var askedSkipPlan = executesPlan ? false : request.SkipPlan;
        var advising = !planOnly && !racing
            && (advisorOn || advisorHybrid || string.Equals(advisorMode, AdvisorShadow, StringComparison.OrdinalIgnoreCase));
        var previousWorker = PreviousWorkerOf(previous);
        var read = advising ? await ReadSignalsAsync(repoRoot!, ct).ConfigureAwait(false) : RouteSignals.Empty;
        Task<(AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)> Advise(
            IReadOnlyList<string> names, bool autoWorkers) =>
            SuggestAsync(
                new AdvisorInput(request.Prompt!, conversation?.Text, [], read, previousWorker), names, autoWorkers,
                request.ForceClaude ?? false, settings.Router.WarnAtPercent, routingTokens, ct);

        // Recorded over every worker, even when the request names some: it is compared with what was chosen.
        var advice = advising
            ? (await Advise([.. catalog.All.Select(e => e.Name)], autoWorkers: true).ConfigureAwait(false)).Suggestion
            : null;
        // A routed change to a cheap worker always gets a plan, so the advice says the same: otherwise it would
        // diverge from the router on every such job. A request that skips the plan keeps the advice as it is.
        if (advice is { Exit: "direct", Worker.Length: > 0 } && askedSkipPlan != true
            && ClaudeRouter.WithPlanForCheapWorker(
                new RouteDecision(false, advice.Worker, null, null, false, RouteReasons.Advisor, RouteReasons.Advisor, true),
                settings.Router, catalog.Get(advice.Worker)).Plan)
            advice = advice with { Exit = "plan" };

        // The router only fills what the request left empty; it has nothing to do for a plan-only job.
        RouteDecision? route = null;
        if (router is not null && settings.Router.Enabled && !planOnly && !racing
            && (request.Question is null || askedSkipPlan is null || request.AllowedWorkers is not { Count: > 0 }))
        {
            // A direct worker (`claude`) is never part of a plan, so it is not offered when the request asks for one.
            // Workers named by the request are never dropped for their window; the others are, when the prompt is too big.
            IReadOnlyList<string> candidates = given is not null ? allowed
                : [.. ContextFit.Filter(
                        [.. catalog.All.Where(e => askedSkipPlan != false || !e.Direct)], routingTokens, settings.ContextRouting)
                    .Fit.Select(e => e.Name)];
            if (advisorOn)
            {
                var (suggestion, usable) = await Advise(candidates, autoWorkers: given is null).ConfigureAwait(false);
                route = AdvisedRoute(suggestion, usable, candidates, given is null, settings.Router);
            }
            else if (advisorHybrid)
            {
                var (suggestion, usable) = await Advise(candidates, autoWorkers: given is null).ConfigureAwait(false);
                if (string.Equals(suggestion.Confidence, "high", StringComparison.OrdinalIgnoreCase) && suggestion.Worker.Length > 0)
                    route = AdvisedRoute(suggestion, usable, candidates, given is null, settings.Router);
                else
                    route = await router.DecideAsync(new RouteRequest(
                        request.Prompt!, repoRoot!, candidates, request.ForceClaude ?? false, previous?.Prompt,
                        AutoWorkers: given is null, Conversation: conversation?.Text, PreviousWorker: previousWorker), ct).ConfigureAwait(false);
            }
            else
            {
                route = await router.DecideAsync(new RouteRequest(
                    request.Prompt!, repoRoot!, candidates, request.ForceClaude ?? false, previous?.Prompt,
                    AutoWorkers: given is null, Conversation: conversation?.Text, PreviousWorker: previousWorker), ct).ConfigureAwait(false);
            }
        }

        // A question only reads the repository: it never plans, verifies or escalates. Asking for a plan means a change.
        var question = !racing && (request.Question ?? (askedSkipPlan != false && route?.Question == true));

        // Without a router, the classifier skips planning for small single-action requests (and then also retries them
        // through the lead if they fail). A plan-only job exists to produce a plan, so it is never skipped.
        var autoSkipped = route is null
            && !racing
            && !question
            && askedSkipPlan is null
            && !planOnly
            && (options?.Value.Lead.AutoSkipPlan ?? false)
            && PlanHeuristic.ShouldSkipPlan(request.Prompt!, out _);
        // A direct worker chosen by the router always runs directly.
        // A race has one subtask per contestant and no plan; a loser is not retried through the lead.
        var skipPlan = racing || question
            || (askedSkipPlan
                ?? (route is null ? autoSkipped : !route.Plan || (given is null && catalog.Get(route.Worker).Direct)));
        // A routed change that runs directly is retried through the lead if it fails.
        var escalateOnFailure = !racing && !question && (request.EscalateOnFailure
            ?? (route is null ? autoSkipped : skipPlan && (given is null || request.SkipPlan is null)));

        if (given is null && !racing)
        {
            // The default workers that cannot hold the prompt are left out.
            IReadOnlyList<string> chosen = !skipPlan ? FitNames(DefaultWorkers, routingTokens, settings) : [route?.Worker ?? "dsh"];
            allowed = ResolveWorkers(chosen, Error);
            if (errors.Count > 0)
                throw new JobValidationException(errors);
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        var effort = string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim();
        RouteDecision? decision = null;
        if (route is not null)
        {
            // A direct job runs on its first worker; the routed model and effort belong only to the routed one.
            var worker = skipPlan ? allowed[0] : route.Worker;
            var same = string.Equals(worker, route.Worker, StringComparison.OrdinalIgnoreCase);
            decision = route with
            {
                Question = question,
                Worker = worker,
                Model = model ?? (same ? route.Model : null),
                Effort = effort ?? (same ? route.Effort : null),
                Plan = !skipPlan,
                AutoWorkers = given is null,
                Exit = ClaudeRouter.ExitOf(question, !skipPlan),
            };
        }
        else if (!racing && (model is not null || effort is not null))
        {
            // The decision is what carries model and effort to the worker.
            decision = new RouteDecision(question, allowed[0], model, effort, !skipPlan, ExplicitRequestReason, RuleRouter.Source,
                AutoWorkers: false, Exit: ClaudeRouter.ExitOf(question, !skipPlan));
        }

        // Every advising mode records what the bandit would pick; only "bandit" uses it, and only when Capataz chose
        // the workers. A model named by the request is never replaced.
        if (advising && decision is not null)
        {
            var forceClaude = request.ForceClaude ?? false;
            var apply = advisorBandit && decision.AutoWorkers && model is null && !forceClaude
                && !catalog.Get(decision.Worker).Direct;
            decision = await WithBanditAsync(
                decision, given is null ? FitNames(DefaultWorkers, routingTokens, settings) : allowed, read, repoRoot!,
                request.Prompt!.Length, apply, forceClaude, routingTokens, ct).ConfigureAwait(false);
            // A direct job runs on its only allowed worker.
            if (skipPlan && decision.Bandit is { Applied: true })
                allowed = [decision.Worker];
        }

        var testCommand = string.IsNullOrWhiteSpace(request.TestCommand) ? previous?.TestCommand : request.TestCommand.Trim();
        var buildCommand = string.IsNullOrWhiteSpace(request.BuildCommand) ? previous?.BuildCommand : request.BuildCommand.Trim();
        // A thread that started with a question has no commands to inherit: a change in it takes the project's.
        if (!question && previous is not null && projects is not null && (testCommand is null || buildCommand is null))
        {
            var (test, build, _) = await projects.ResolveCommandsAsync(repoRoot!, ct).ConfigureAwait(false);
            testCommand ??= test;
            buildCommand ??= build;
        }

        // A bug fix must come with a test that fails on the base commit; the check never fails the job.
        var reproTest = !planOnly && !question && testCommand is not null
            && (request.ReproTest
                ?? (string.Equals(settings.Repro.Mode?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                    && BugFixDetector.IsBugFix(request.Prompt!, issues)));

        var job = new JobCreated(
            repoRoot!,
            request.Prompt!,
            question ? null : testCommand,
            question ? null : buildCommand,
            allowed,
            baseRef,
            baseCommit!,
            planOnly,
            request.ForceClaude ?? false,
            skipPlan,
            escalateOnFailure,
            ContinuesFrom: previous?.Id,
            Question: question,
            Decision: decision,
            ContextCut: conversation?.Cut ?? false,
            Behind: behind,
            Issues: issues,
            Advice: advice,
            Review: request.Review == true,
            Race: race,
            PromptTokens: promptTokens,
            ReproTest: reproTest);
        return await CreateFromAsync(job, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The names of <paramref name="names"/> whose context window holds the prompt. Never empty when
    /// <paramref name="names"/> is not: with none that fits, the one with the largest window stays.
    /// </summary>
    private IReadOnlyList<string> FitNames(IReadOnlyList<string> names, int? promptTokens, CapatazOptions settings) =>
        [.. ContextFit.Filter([.. names.Select(catalog.Get)], promptTokens, settings.ContextRouting).Fit.Select(e => e.Name)];

    /// <summary>
    /// <paramref name="decision"/> with the bandit's trace and, when <paramref name="apply"/>, with the worker and model
    /// of its arm. A failure of the bandit never stops the job: the decision stays as it was.
    /// </summary>
    private async Task<RouteDecision> WithBanditAsync(
        RouteDecision decision, IReadOnlyList<string> names, RouteSignals read, string repoPath, int promptChars,
        bool apply, bool forceClaude, int? promptTokens, CancellationToken ct)
    {
        if (bandit is null)
            return decision;
        try
        {
            var (eligible, _) = await catalog.EligibleAsync(names, forceClaude, ct, promptTokens).ConfigureAwait(false);
            var trace = await bandit.SuggestAsync(
                eligible, read, ArmStatistics.RepoKey(repoPath), decision.Question ? "question" : "change", promptChars,
                apply, Random.Shared, ct).ConfigureAwait(false);
            if (trace is null || !apply)
                return decision with { Bandit = trace };

            // Arm ids are lower case: the names come back as the catalog writes them.
            var (name, model) = ArmIds.Parse(trace.SuggestedArm);
            var entry = eligible.First(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            var same = string.Equals(entry.Name, decision.Worker, StringComparison.OrdinalIgnoreCase);
            return decision with
            {
                Worker = entry.Name,
                Model = entry.Models.FirstOrDefault(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase)),
                // Another worker keeps the effort only if it has it.
                Effort = same ? decision.Effort
                    : entry.Efforts.FirstOrDefault(e => string.Equals(e, decision.Effort, StringComparison.OrdinalIgnoreCase)),
                Bandit = trace,
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return decision;
        }
    }

    /// <summary>The signals only help the advice: failing to read them never stops the job.</summary>
    private async Task<RouteSignals> ReadSignalsAsync(string repoPath, CancellationToken ct)
    {
        if (signals is null)
            return RouteSignals.Empty;
        try
        {
            return await signals.GetAsync(repoPath, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return RouteSignals.Empty;
        }
    }

    /// <summary>
    /// The advice over the workers of <paramref name="names"/> that can be chosen, filtered as the router does: quota
    /// and budget only remove one when Capataz chose the workers. All of them when the eligibility cannot be read.
    /// </summary>
    private async Task<(AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)> SuggestAsync(
        AdvisorInput input, IReadOnlyList<string> names, bool autoWorkers, bool forceClaude, double warnAtPercent,
        int? promptTokens, CancellationToken ct)
    {
        IReadOnlyList<WorkerEntry> usable;
        try
        {
            var (eligible, excluded) = await catalog.EligibleAsync(names, forceClaude, ct, promptTokens).ConfigureAwait(false);
            usable = autoWorkers
                ? eligible
                : names.Where(name => !excluded.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
                        && x.Reason is WorkerExclusions.NotRegistered or WorkerExclusions.NoExecutable))
                    .Select(catalog.Get).ToList();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            usable = names.Select(catalog.Get).ToList();
        }
        return (RuleAdvisor.Suggest(input with { Eligible = usable }, warnAtPercent), usable);
    }

    /// <summary>
    /// The routing decision made from the advice. Without a suggested worker (none that is not direct can be chosen)
    /// the first usable candidate takes the job.
    /// </summary>
    private RouteDecision AdvisedRoute(
        AdvisorSuggestion advice, IReadOnlyList<WorkerEntry> usable, IReadOnlyList<string> candidates, bool autoWorkers,
        RouterOptions routing)
    {
        var worker = advice.Worker.Length > 0 ? advice.Worker
            : usable.Count > 0 ? usable[0].Name
            : candidates.Count > 0 ? candidates[0]
            : DefaultAllowedWorkers[0];
        var entry = catalog.Get(worker);
        var question = advice.Exit == "answer";
        var decision = new RouteDecision(question, worker, null, advice.Effort,
            advice.Exit == "plan" && !entry.Direct, RouteReasons.Advisor, RouteReasons.Advisor, autoWorkers);
        // The same rule as for a routed change: a cheap worker always gets a plan.
        return ClaudeRouter.WithPlanForCheapWorker(decision, routing, entry);
    }

    /// <summary>The integration branch a continuation of <paramref name="previous"/> builds on, if it builds on one.</summary>
    private static string? CarriedBranch(JobState previous) =>
        !ChangedNoFile(previous) ? previous.IntegrationBranch
        : previous.ContinuesFrom is not null && previous.BaseRef.StartsWith("capataz/", StringComparison.Ordinal) ? previous.BaseRef
        : null;

    public static string? PreviousWorkerOf(JobState? previous) =>
        previous?.Subtasks.LastOrDefault(s => s.Status == SubtaskStatus.Succeeded)?.Worker
        ?? previous?.Routes.LastOrDefault(r => !string.Equals(r.Target, "lead", StringComparison.OrdinalIgnoreCase))?.Route.Worker
        ?? previous?.Decision?.Worker
        ?? previous?.Subtasks.LastOrDefault()?.Worker;

    /// <summary>A question, a planned-only job, or a change that ended without changing any file: there is nothing to build on.</summary>
    private static bool ChangedNoFile(JobState job) =>
        job.Question || job.NoChanges || job.Status == JobStatus.Planned;

    /// <summary>The registered names of <paramref name="names"/>, without repeats; the first unknown one is an error.</summary>
    private List<string> ResolveWorkers(IReadOnlyList<string> names, Action<string, string> error)
    {
        var resolved = new List<string>();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || workers.Find(name.Trim()) is not { } worker)
            {
                error("allowedWorkers", $"Unknown worker '{name}'. Available: {string.Join(", ", workers.Names.Order())}.");
                break;
            }
            if (!resolved.Contains(worker.Name))
                resolved.Add(worker.Name);
        }
        return resolved;
    }

    /// <summary>Writes job.created for an already validated job and starts it (the repository is not checked again).</summary>
    public async Task<JobState> CreateFromAsync(JobCreated job, CancellationToken ct = default)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var created = await store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null), ct).ConfigureAwait(false);
        host.Start(jobId, job);
        return JobProjection.Fold([created], DateTimeOffset.UtcNow);
    }

    public async Task<JobState?> GetAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        // Only a stream that is itself a job starts with job.created; task streams of the same id do not exist.
        return events.Count == 0 || events[0].Type != JobEventTypes.JobCreated
            ? null
            : JobProjection.Fold(events, DateTimeOffset.UtcNow);
    }

    /// <summary>Unified diff from the job's base commit to its integration branch.</summary>
    public async Task<JobDiff> DiffAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiff(JobDiffStatus.NotFound, null);
        if (!state.IsTerminal)
            return new JobDiff(JobDiffStatus.NotFinished, null);
        if (state.IntegrationBranch is not { } branch
            || !await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
            return new JobDiff(JobDiffStatus.NoIntegration, null);
        return new JobDiff(JobDiffStatus.Ok, await worktrees.DiffAsync(state.RepoPath, state.BaseCommit, branch, ct).ConfigureAwait(false));
    }

    /// <summary>Deletes the integration branch and the subtask branches of a finished job. Never touches the user's branch.</summary>
    public async Task<JobDiscardResult> DiscardAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new JobDiscardResult(JobDiscardStatus.NotFound, []);
        if (!state.IsTerminal)
            return new JobDiscardResult(JobDiscardStatus.NotFinished, []);

        var branches = new List<string>();
        if (state.IntegrationBranch is { } integration)
            branches.Add(integration);
        foreach (var s in state.Subtasks)
        {
            var name = JobScheduler.BranchName(jobId, s.Id);
            if (!branches.Contains(name))
                branches.Add(name);
        }

        var deleted = new List<string>();
        foreach (var branch in branches)
        {
            if (!await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                continue;
            await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
            deleted.Add(branch);
        }
        return new JobDiscardResult(JobDiscardStatus.Ok, deleted);
    }

    /// <summary>
    /// Runs again a job that the server stopped ("interrupted"), in the same job: the saved plan is reused and subtasks
    /// whose branch still holds their commit are kept. Anything else starts over; its leftover branches are deleted first.
    /// </summary>
    public async Task<JobResumeResult> ResumeAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0 || events[0].Type != JobEventTypes.JobCreated)
            return new JobResumeResult(JobResumeStatus.NotFound, []);
        if (host.IsRunning(jobId))
            return new JobResumeResult(JobResumeStatus.AlreadyRunning, []);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Status != JobStatus.Failed
            || state.Reason?.StartsWith("interrupted", StringComparison.Ordinal) != true)
            return new JobResumeResult(JobResumeStatus.NotResumable, [],
                "Only a job that the server interrupted can be resumed.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobResumeResult(JobResumeStatus.NotResumable, [], $"'{state.RepoPath}' is no longer a git repository.");

        var kept = new List<string>();
        foreach (var s in state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded))
        {
            var tip = await worktrees.ResolveCommitAsync(state.RepoPath, $"refs/heads/{JobScheduler.BranchName(jobId, s.Id)}", ct)
                .ConfigureAwait(false);
            if (tip is not null && (s.Commit is null || string.Equals(tip, s.Commit, StringComparison.OrdinalIgnoreCase)))
                kept.Add(s.Id);
        }

        // Leftovers of what did not finish: a partial subtask branch or a half-built integration branch.
        var leftovers = (state.Plan?.Subtasks ?? []).Where(s => !kept.Contains(s.Id))
            .Select(s => JobScheduler.BranchName(jobId, s.Id))
            .Append(JobIntegrator.BranchName(jobId));
        foreach (var branch in leftovers)
        {
            if (await worktrees.BranchExistsAsync(state.RepoPath, branch, ct).ConfigureAwait(false))
                await worktrees.DeleteBranchAsync(state.RepoPath, branch, ct).ConfigureAwait(false);
        }

        var created = events[0].GetPayload<JobCreated>() with { PlanOnly = state.PlanOnly };
        await store.AppendAsync(jobId, JobEventTypes.JobResumed, new JobResumed(kept),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        host.Start(jobId, created, new JobResume(state.Plan, kept));
        return new JobResumeResult(JobResumeStatus.Resumed, kept);
    }

    /// <summary>Executes the saved plan of a <see cref="JobStatus.Planned"/> job without calling the lead again.</summary>
    public async Task<JobExecutePlanResult> ExecutePlanAsync(string jobId, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0 || events[0].Type != JobEventTypes.JobCreated)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotFound);
        if (host.IsRunning(jobId))
            return new JobExecutePlanResult(JobExecutePlanStatus.AlreadyRunning);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Status != JobStatus.Planned || state.Plan is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                "Only a job whose plan is ready can be executed.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                $"'{state.RepoPath}' is no longer a git repository.");
        if (await worktrees.ResolveCommitAsync(state.RepoPath, state.BaseCommit, ct).ConfigureAwait(false) is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                $"Base commit '{state.BaseCommit}' no longer exists in '{state.RepoPath}'.");

        await store.AppendAsync(jobId, JobEventTypes.PlanApproved, new PlanApproved(),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        var created = events[0].GetPayload<JobCreated>() with { PlanOnly = false };
        host.Start(jobId, created, new JobResume(state.Plan, []));
        return new JobExecutePlanResult(JobExecutePlanStatus.Started);
    }

    public async Task<CancelOutcome> CancelAsync(string jobId, CancellationToken ct = default)
    {
        var state = await GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return CancelOutcome.NotFound;
        if (state.IsTerminal)
            return CancelOutcome.AlreadyFinished;

        if (host.Cancel(jobId))
            return CancelOutcome.CancellationRequested;

        if ((await GetAsync(jobId, ct).ConfigureAwait(false))!.IsTerminal)
            return CancelOutcome.AlreadyFinished; // finished between our read and the cancel

        // Not running here (orphaned): nothing will write the end of this job, so record it directly.
        var completed = state.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).Select(s => s.Id).ToList();
        await store.AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled("Cancelled before start.", completed),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return CancelOutcome.Cancelled;
    }
}
