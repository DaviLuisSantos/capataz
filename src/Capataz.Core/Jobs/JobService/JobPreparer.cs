using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Everything that may be slow before a job can start: reading the context and routing.</summary>
internal sealed class JobPreparer(
    IEventStore store,
    WorktreeManager worktrees,
    IWorkerCatalog catalog,
    IOptions<CapatazOptions> options,
    IRouter router,
    IssueReader issueReader,
    ProjectStore projects,
    TimeProvider time,
    IApprovedJobs approvedJobs,
    WorkerSelection selection)
{
    private const string AdvisorShadow = "shadow";
    private const string AdvisorHybrid = "hybrid";
    private const string AdvisorOn = "on";
    private const string AdvisorBandit = "bandit";

    /// <summary>
    /// Everything that may be slow before a job can start: the conversation, the cited issues and the signals (read at
    /// the same time), then the routing. Throws <see cref="JobValidationException"/> when the request
    /// cannot be carried out after all.
    /// </summary>
    internal async Task<JobCreated> PrepareAsync(ValidatedRequest validated, CancellationToken ct, string? jobId = null)
    {
        using var privacy = Privacy.DataScope.Enter(options.Value, validated.RepoRoot);
        var job = await PrepareCoreAsync(validated, ct, jobId).ConfigureAwait(false);
        return job with { SentTo = privacy.Sent };
    }

    private async Task<JobCreated> PrepareCoreAsync(ValidatedRequest validated, CancellationToken ct, string? jobId)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string field, string message) => errors[field] = [message];

        var request = validated.Request;
        var settings = validated.Settings;
        var planOnly = validated.PlanOnly;
        var race = validated.Race;
        var racing = race is not null;
        var previous = validated.Previous;
        // The commands and the cited issues belong to the folder: after a change of folder they are not inherited.
        var sameFolder = validated.FolderChanged ? null : previous;
        var given = validated.Given;
        var allowed = validated.Allowed.ToList();
        var repoRoot = validated.RepoRoot;
        var baseRef = validated.BaseRef;
        var baseCommit = validated.BaseCommit;
        var chat = validated.Chat;

        // Pull and push are done by the server itself: no router, lead or worker. Like a question, such a job leaves
        // nothing to build on; the commands are kept to verify what gets pushed.
        if (!chat && settings.GitSync && !planOnly && request.Question != true && request.Plan is null
            && GitSyncRequest.Parse(request.Prompt) is { } sync)
        {
            if (FolderAdoption.IsAdopted(repoRoot))
            {
                Error("prompt", $"'{repoRoot}' is a folder without git adopted by Capataz: it has no remote, so there is nothing "
                    + "to pull or push.");
                throw new JobValidationException(errors);
            }
            var head = await worktrees.ResolveCommitAsync(repoRoot, "HEAD", ct).ConfigureAwait(false);
            return new JobCreated(
                repoRoot,
                request.Prompt!,
                string.IsNullOrWhiteSpace(request.TestCommand) ? sameFolder?.TestCommand : request.TestCommand.Trim(),
                string.IsNullOrWhiteSpace(request.BuildCommand) ? sameFolder?.BuildCommand : request.BuildCommand.Trim(),
                allowed.Count > 0 ? allowed : selection.DefaultWorkers,
                "HEAD",
                head ?? baseCommit,
                PlanOnly: false,
                SkipPlan: true,
                ContinuesFrom: previous?.Id,
                Question: true,
                GitSync: sync.Operation,
                McpServers: request.McpServers,
                Origin: validated.Origin,
                TestBase: validated.TestBase,
                TestsMayChange: validated.TestsMayChange);
        }

        // A worker the request named must be allowed; those inherited or of the repository's file are only left out.
        if (request.AllowedWorkers is { Count: > 0 })
            selection.ResolveWorkers(allowed, Error);
        else if (allowed.Count > 0 && allowed.Where(w => Privacy.DataScope.Refusal(w) is null).ToList() is { Count: > 0 } kept)
            allowed = kept;
        else if (allowed.Count > 0)
            selection.ResolveWorkers(allowed, Error);
        else
            selection.RequireAllowed();
        if (errors.Count > 0)
            throw new JobValidationException(errors);

        // The rule advisor costs no call. In shadow it is only recorded; in hybrid it decides high-confidence prompts; when on, it takes the router's place.
        // "bandit" decides question and plan as hybrid does, and then the bandit picks worker and model.
        var advisorMode = settings.Router.Advisor?.Trim();
        var advisorOn = string.Equals(advisorMode, AdvisorOn, StringComparison.OrdinalIgnoreCase);
        var advisorBandit = string.Equals(advisorMode, AdvisorBandit, StringComparison.OrdinalIgnoreCase);
        var advisorHybrid = advisorBandit || string.Equals(advisorMode, AdvisorHybrid, StringComparison.OrdinalIgnoreCase);
        var advising = !chat && !planOnly && !racing
            && (advisorOn || advisorHybrid || string.Equals(advisorMode, AdvisorShadow, StringComparison.OrdinalIgnoreCase));

        // The issues the request cites (or, for a follow-up that cites none, the previous request): not every worker can
        // reach GitHub.
        var cited = IssueReader.References(request.Prompt);
        if (cited.Count == 0)
            cited = IssueReader.References(sameFolder?.Prompt);

        // What the earlier jobs of the thread said (the router reads it, and the job records whether it had to be cut),
        // the cited issues and the signals of the advice: none depends on another, so they are read at the same time.
        var conversationTask = ConversationBuilder.BuildAsync(store, previous?.Id, settings.ContextMaxChars, ct);
        var issuesTask = chat || issueReader is null ? Task.FromResult<string?>(null) : issueReader.ReadAsync(repoRoot, cited, ct);
        var signalsTask = !chat && (advising || settings.Router.WorkerByRules || settings.Duel.Enabled) ? selection.ReadSignalsAsync(repoRoot, ct) : Task.FromResult(RouteSignals.Empty);
        await Task.WhenAll(conversationTask, issuesTask, signalsTask).ConfigureAwait(false);
        var conversation = await conversationTask.ConfigureAwait(false);
        var issues = await issuesTask.ConfigureAwait(false);
        var read = await signalsTask.ConfigureAwait(false);

        // How big the first prompt is: a worker whose context window cannot hold it is not offered, unless the request
        // named the workers.
        var promptTokens = TokenEstimator.ForJob(
            request.Prompt!, conversation?.Text, issues, chat || request.Question == true ? settings.Lead.RepoMapMaxChars : 0,
            settings.ContextRouting);
        int? routingTokens = given is null ? promptTokens : null;

        // Quotas, budget and health are read once for every worker the job may consider; each use narrows that reading.
        var forceClaude = request.ForceClaude ?? false;
        IReadOnlyList<string> considered = [.. catalog.All.Select(e => e.Name).Concat(allowed).Concat(selection.FallbackWorkers)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        var everyone = new Lazy<Task<Eligibility>>(() => catalog.EligibleAsync(considered, forceClaude, ct));
        Task<Eligibility> Eligible(IReadOnlyList<string> names, int? tokens) => selection.NarrowAsync(everyone, names, tokens, settings);
        // A worker the request named stays a choice even without quota.
        Task<Eligibility> Named(IReadOnlyList<string> names, int? tokens) => selection.NarrowAsync(everyone, names, tokens, settings, named: true);
        // Null when the eligibility cannot be read: the job then goes on as if every worker could be used.
        async Task<Eligibility?> TryEligible(IEnumerable<WorkerEntry> entries, int? tokens)
        {
            try
            {
                return await Eligible([.. entries.Select(e => e.Name)], tokens).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }

        // The contestants: one worker per model family, the cheapest families first. Only workers named by the request
        // limit the pool (a continuation does not inherit them). No router, advisor or bandit has a say.
        if (race is { } size)
        {
            var (eligible, _) = await (request.AllowedWorkers is { Count: > 0 }
                ? Named(allowed, promptTokens)
                : Eligible([.. catalog.All.Select(e => e.Name)], promptTokens)).ConfigureAwait(false);
            var picks = RaceRoster.Pick(eligible, size);
            if (picks is null)
            {
                var listed = eligible.Count == 0 ? "nenhum" : string.Join(", ", eligible.Select(e => e.Name));
                Error("race", $"--race {size} precisa de {size} workers de famílias diferentes; elegíveis: {listed}.");
                throw new JobValidationException(errors);
            }
            allowed = [.. picks.Select(e => e.Name)];
        }

        // Carrying out an earlier plan has several steps: unless the request says otherwise, the lead splits it. A request
        // that names only direct workers cannot be planned.
        var executesPlan = !chat && !planOnly && !racing && request.SkipPlan is null && request.Question != true && previous is not null
            && (given is null || allowed.Any(name => !catalog.Get(name).Direct))
            && PlanExecutionRequest.Matches(request.Prompt!, previous.Prompt, previous.Answer);
        // A kind other than code asks for a delivery, like a request that says it is a change. When the kind comes from the
        // folder or the thread, the router still decides on what may be a question.
        var declaredChange = request.Question == false || request.Plan is not null || (validated.Kind != JobKinds.Code
            && (!string.IsNullOrWhiteSpace(request.Kind) || !ChangeOrder.MayBeQuestion(request.Prompt)));
        // The voice is made between the contract and the scenes: a video run directly has no such step.
        var narrated = !chat && !racing && request.SkipPlan is null && declaredChange
            && (given is null || allowed.Any(name => !catalog.Get(name).Direct))
            && NarrationRequest.NeedsVoiceSteps(validated.Kind, request.Prompt);
        // A plan of the caller takes the place of the lead.
        var askedSkipPlan = request.Plan is not null ? true : executesPlan || narrated ? false : request.SkipPlan;

        // When Capataz chooses the worker and quota leaves it nobody, the job ends here, before any call is paid for. A
        // direct worker (`claude`) is never part of a plan, so it does not count when the request asks for one.
        IReadOnlyList<WorkerEntry> offered = forceClaude
            ? [.. catalog.All.Where(e => askedSkipPlan != false || !e.Direct)]
            : selection.First(catalog.All.Where(e => askedSkipPlan != false || !e.Direct));
        var available = given is null && !racing ? await TryEligible(offered, null).ConfigureAwait(false) : null;
        if (!planOnly && WorkerSelection.OutOfQuota(available))
            throw await selection.NoQuotaAsync(available!.Excluded, read, repoRoot, ct).ConfigureAwait(false);
        bool Exhausted(string name) => available?.Excluded.Any(x => x.Reason == WorkerExclusions.QuotaExhausted
            && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) == true;

        // The plan-skip signals of a change whose plan nobody asked for: recorded on the decision either way, used to
        // skip the plan only with Lead:PlanSkipSignals on.
        var planSignals = !chat && !racing && !planOnly && request.Question != true && askedSkipPlan is null
            ? await PlanSignalsAsync(request.Prompt!, repoRoot, settings.Lead, ct).ConfigureAwait(false)
            : null;
        var cheapSkipSignals = settings.Lead.PlanSkipSignals
            && PlanHeuristic.IsSimple(request.Prompt!, !string.IsNullOrWhiteSpace(conversation?.Text))
                ? planSignals
                : null;
        var previousWorker = PreviousWorkerOf(previous);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        Task<(AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)> Advise(
            IReadOnlyList<string> names, bool autoWorkers) =>
            selection.SuggestAsync(
                new AdvisorInput(request.Prompt!, conversation?.Text, [], read, previousWorker, At: now, Price: settings.Dsh.Price,
                    PreferIdle: settings.Router.PreferIdleSubscription, PlanSkipSignals: settings.Lead.PlanSkipSignals,
                    Router: settings.Router),
                names, autoWorkers, settings.Router.EffectiveWarnAtPercent, routingTokens, Eligible, ct);

        // Recorded over every worker, even when the request names some: it is compared with what was chosen.
        var advice = advising
            ? (await Advise([.. catalog.All.Select(e => e.Name)], autoWorkers: true).ConfigureAwait(false)).Suggestion
            : null;
        // A routed change to a cheap worker always gets a plan, so the advice says the same: otherwise it would
        // diverge from the router on every such job. A request that skips the plan keeps the advice as it is.
        if (advice is { Exit: "direct", Worker.Length: > 0 } && askedSkipPlan != true
            && ClaudeRouter.WithPlanForCheapWorker(
                new RouteDecision(false, advice.Worker, null, null, false, RouteReasons.Advisor, RouteReasons.Advisor, true),
                settings.Router, catalog.Get(advice.Worker), skipSignals: cheapSkipSignals).Plan)
            advice = advice with { Exit = "plan" };

        // An AI client has to be able to predict what its request does, and it can ask for either arm with skipPlan: its
        // jobs are never drawn for the lead trial.
        var planTrial = validated.Origin?.Channel == JobOrigin.Mcp ? null : Random.Shared;

        // The router only fills what the request left empty; it has nothing to do for a plan-only job.
        RouteDecision? route = null;
        var routerDecides = validated.Kind != JobKinds.Code && !declaredChange;
        if (!chat && router is not null && settings.Router.Enabled && !planOnly && !racing
            && (request.Question is null || askedSkipPlan is null || request.AllowedWorkers is not { Count: > 0 }))
        {
            // Workers named by the request are never dropped for their quota or window; the others are, without quota or
            // when the prompt is too big.
            IReadOnlyList<string> candidates = given is not null ? allowed
                : [.. ContextFit.Filter([.. offered.Where(e => !Exhausted(e.Name))], routingTokens, settings.ContextRouting)
                    .Fit.Select(e => e.Name)];
            if (advisorOn)
            {
                var (suggestion, usable) = await Advise(candidates, autoWorkers: given is null).ConfigureAwait(false);
                route = selection.AdvisedRoute(suggestion, usable, candidates, given is null, settings.Router, cheapSkipSignals, planTrial);
            }
            else
            {
                // The router model only classifies when the worker is chosen by rule (Router:WorkerByRules).
                (AdvisorSuggestion Suggestion, IReadOnlyList<WorkerEntry> Usable)? advised =
                    advisorHybrid || settings.Router.WorkerByRules
                        ? await Advise(candidates, autoWorkers: given is null).ConfigureAwait(false)
                        : null;
                // In a thread the advisor is sure of any short prompt it does not take for a question ("E quantas páginas tem?").
                if (advisorHybrid && advised is { } a && !(routerDecides && a.Suggestion.Exit != "answer")
                    && string.Equals(a.Suggestion.Confidence, "high", StringComparison.OrdinalIgnoreCase) && a.Suggestion.Worker.Length > 0)
                    route = selection.AdvisedRoute(a.Suggestion, a.Usable, candidates, given is null, settings.Router, cheapSkipSignals, planTrial);
                else
                    route = await router.DecideAsync(new RouteRequest(
                        request.Prompt!, repoRoot, candidates, forceClaude, previous?.Prompt,
                        AutoWorkers: given is null, Conversation: conversation?.Text, PreviousWorker: previousWorker,
                        RuleWorker: settings.Router.WorkerByRules && advised?.Suggestion.Worker is { Length: > 0 } w ? w : null,
                        SkipSignals: cheapSkipSignals, JobId: jobId, PlanTrial: planTrial is not null),
                        ct).ConfigureAwait(false);
            }
            // The router only names its candidates; should it name a spent worker, a usable one takes the job.
            if (given is null && Exhausted(route.Worker) && available!.Eligible is [var first, ..])
                route = route with { Worker = first.Name, Model = null, Effort = null };
            // Routers answer "question" when in doubt; a plain order to change must not end read-only with nothing done.
            // A request that says it is a change settles it, so the cheap-worker rule applies to it like to any routed change.
            if (route.Question && (declaredChange || (request.Question is null && ChangeOrder.IsClear(request.Prompt))))
                route = ClaudeRouter.WithPlanForCheapWorker(
                    route with { Question = false }, settings.Router, catalog.Get(route.Worker), planTrial, cheapSkipSignals);
        }

        // A question only reads the repository: it never plans, verifies or escalates. Asking for a plan means a change.
        var question = chat || (!racing && (request.Question ?? (!declaredChange && askedSkipPlan != false && route?.Question == true)));
        if (request.WebSearch == true && !chat && !question)
        {
            Error("webSearch", "WebSearch só é permitido em conversa (chat) ou pergunta (question), nunca em jobs que alteram arquivos.");
            throw new JobValidationException(errors);
        }

        // Without a router, the classifier skips planning for small single-action requests (and then also retries them
        // through the lead if they fail). A plan-only job exists to produce a plan, so it is never skipped.
        var autoSkipped = route is null
            && !racing
            && !question
            && askedSkipPlan is null
            && !planOnly
            && (options?.Value.Lead.AutoSkipPlan ?? false)
            && PlanHeuristic.ShouldSkipPlan(request.Prompt!, out _)
            // With the plan-skip signals on, the repository must also be known and the request add no dependency.
            && (!settings.Lead.PlanSkipSignals || planSignals is { AllowSkip: true });
        // A direct worker chosen by the router always runs directly.
        // A race has one subtask per contestant and no plan; a loser is not retried through the lead.
        var skipPlan = racing || question
            || (askedSkipPlan
                ?? (route is null ? autoSkipped : !route.Plan || (given is null && catalog.Get(route.Worker).Direct)));
        // A routed change that runs directly is retried through the lead if it fails. An AI client that asked to skip the
        // plan, or wrote it, decides by itself what to do with a failure.
        var callerDecides = request.Plan is not null
            || (request.SkipPlan == true && validated.Origin?.Channel == JobOrigin.Mcp);
        var escalateOnFailure = !racing && !question && (request.EscalateOnFailure
            ?? (!callerDecides && (route is null ? autoSkipped : skipPlan && (given is null || request.SkipPlan is null))));

        if (given is null && !racing)
        {
            // The default workers that cannot be used now or cannot hold the prompt are left out.
            var defaults = await TryEligible(selection.DefaultWorkers.Select(catalog.Get), skipPlan ? null : routingTokens).ConfigureAwait(false);
            IReadOnlyList<string> chosen;
            // A chat with MCP servers goes to the first worker that may use all of them. Without one it goes on as usual,
            // and the job records which servers were left out.
            List<McpServerConfig> servers = chat
                ? [.. (validated.McpServers ?? []).Select(n => settings.McpServers.GetValueOrDefault(n.Trim())).OfType<McpServerConfig>()]
                : [];
            if (servers.Any(s => s.ReadTools is { Count: > 0 })
                && await TryEligible(catalog.All.Where(e => e.AnswersInPlace && e.Mcp == McpSupport.Gated), null)
                    .ConfigureAwait(false) is { Eligible: [var withMcp, ..] })
                chosen = [withMcp.Name];
            // A chat without a repository can only be answered in place: the first worker that may do so.
            else if (chat && string.IsNullOrWhiteSpace(repoRoot)
                && await TryEligible(catalog.All.Where(e => e.AnswersInPlace), null).ConfigureAwait(false) is { Eligible: [var inPlace, ..] })
                chosen = [inPlace.Name];
            else if (skipPlan)
                // Without a router, the first default that can be used; a direct worker only when the others have no quota.
                chosen = [route?.Worker ?? defaults?.Eligible.FirstOrDefault()?.Name
                    ?? (WorkerSelection.OutOfQuota(defaults) ? available?.Eligible.FirstOrDefault()?.Name : null) ?? selection.DefaultWorkers[0]];
            else if (defaults is { Eligible.Count: > 0 })
                chosen = [.. defaults.Eligible.Select(e => e.Name)];
            else if (!planOnly && WorkerSelection.OutOfQuota(defaults))
                throw await selection.NoQuotaAsync(defaults!.Excluded, read, repoRoot, ct).ConfigureAwait(false);
            else
                chosen = selection.FitNames(selection.DefaultWorkers, routingTokens, settings);
            allowed = selection.ResolveWorkers(chosen, Error);
            if (errors.Count > 0)
                throw new JobValidationException(errors);
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        // Chat, or the default worker of the workspace: what the workspace chose as its model is inherited unless the
        // request named one.
        if (model is null && validated.WorkspaceDefaultModel is { Length: > 0 } inheritedModel
            && (chat || validated.WorkersFromWorkspaceDefault))
            model = inheritedModel.Trim();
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
                // A draw only counts when it is what decided between the lead and the direct run.
                PlanTrial = route.PlanTrial is { } trial && askedSkipPlan is null && !question
                    && (trial.Arm == PlanTrial.Direct) == skipPlan ? trial : null,
                PlanSignals = question ? null : planSignals,
            };
        }
        else if (chat)
        {
            // A chat job has no routing: it runs on the first allowed worker with whatever model/effort was named.
            decision = new RouteDecision(true, allowed[0], model, effort, false, JobService.ExplicitRequestReason, RuleRouter.Source,
                AutoWorkers: false, Exit: ClaudeRouter.ExitOf(true, false));
        }
        else if (!racing && (model is not null || effort is not null))
        {
            // The decision is what carries model and effort to the worker.
            decision = new RouteDecision(question, allowed[0], model, effort, !skipPlan, JobService.ExplicitRequestReason, RuleRouter.Source,
                AutoWorkers: false, Exit: ClaudeRouter.ExitOf(question, !skipPlan), PlanSignals: question ? null : planSignals);
        }

        // Every advising mode records what the bandit would pick; only "bandit" uses it, and only when Capataz chose
        // the workers. A model named by the request is never replaced.
        if (advising && decision is not null)
        {
            var apply = advisorBandit && decision.AutoWorkers && model is null && !forceClaude
                && !catalog.Get(decision.Worker).Direct;
            decision = await selection.WithBanditAsync(
                decision, given is null ? selection.DefaultWorkers : allowed, read, repoRoot,
                request.Prompt!, apply, routingTokens, given is null ? Eligible : Named, ct).ConfigureAwait(false);
            // A direct job runs on its only allowed worker.
            if (skipPlan && decision.Bandit is { Applied: true })
                allowed = [decision.Worker];
        }

        // What the request named is not up to the route selector of the run either. When Capataz chose the worker, the
        // named model only counts if that worker has it.
        if (decision is not null)
            decision = decision with
            {
                ModelPinned = model is not null && (chat || given is not null
                    || catalog.Get(decision.Worker).Models.Contains(model, StringComparer.OrdinalIgnoreCase)),
                EffortPinned = effort is not null,
            };

        // Who was left out of the automatic choice, and why.
        if (!chat && decision is not null && given is null
            && await TryEligible(catalog.All, routingTokens).ConfigureAwait(false) is { } choice
            && await selection.DescribeAsync(choice.Excluded, read, repoRoot, ct).ConfigureAwait(false) is { Count: > 0 } left)
            decision = decision with { Excluded = left };

        // Duel mode: a plain change that would run on one worker, while a subscription of another family has idle quota,
        // becomes (with the chance of Duel.Rate) a two-way race. Nothing named by the request is overridden.
        var duel = false;
        // A race would drop what the caller already decided.
        var caller = CallerOf(request);
        if (settings.Duel.Enabled && caller is null && request.Plan is null && !racing && !planOnly && !question && skipPlan
            && given is null && model is null && effort is null && previous is null && !forceClaude && allowed.Count == 1)
        {
            var (candidates, _) = await Eligible([.. catalog.All.Select(e => e.Name)], promptTokens).ConfigureAwait(false);
            if (DuelPlanner.Pick(settings.Duel, candidates, catalog.Get(allowed[0]), read.Quotas, Random.Shared.NextDouble()) is { } pair)
            {
                (race, duel, decision, escalateOnFailure) = (2, true, null, false);
                allowed = [.. pair.Select(e => e.Name)];
            }
        }

        // The subtasks of the caller that name no worker get the chosen one; those named join the workers of the job.
        if (request.Plan is { } theirs)
        {
            var plan = JobRequestValidator.PlanOf(theirs, allowed[0]);
            var named = selection.ResolveWorkers([.. plan.Subtasks.Select(s => s.Worker)], (_, message) => Error("plan", message));
            if (errors.Count > 0)
                throw new JobValidationException(errors);
            plan = plan with
            {
                Subtasks = [.. plan.Subtasks.Select(s => s with
                {
                    Worker = named.First(n => string.Equals(n, s.Worker, StringComparison.OrdinalIgnoreCase)),
                })],
            };
            allowed = [.. allowed.Union(named, StringComparer.OrdinalIgnoreCase)];
            caller = new CallerSpec(Plan: plan);
        }

        var testCommand = string.IsNullOrWhiteSpace(request.TestCommand) ? sameFolder?.TestCommand : request.TestCommand.Trim();
        var buildCommand = string.IsNullOrWhiteSpace(request.BuildCommand) ? sameFolder?.BuildCommand : request.BuildCommand.Trim();
        // A thread that started with a question has no commands to inherit: a change in it takes the project's.
        if (!question && previous is not null && projects is not null && (testCommand is null || buildCommand is null))
        {
            var (test, build, _) = await projects.ResolveCommandsAsync(repoRoot, ct).ConfigureAwait(false);
            testCommand ??= test;
            buildCommand ??= build;
        }

        // A bug fix must come with a test that fails on the base commit; the check never fails the job.
        var reproTest = !planOnly && !question && testCommand is not null
            && (request.ReproTest
                ?? (string.Equals(settings.Repro.Mode?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                    && BugFixDetector.IsBugFix(request.Prompt!, issues)));

        // Taken here and not at validation: a question reads the folder itself, and a deferred job sees the folder as it
        // is when it starts.
        if (request.IncludeUncommitted == true && validated.FromCheckout && !question
            && await WorkingSnapshot.CreateIfDirtyAsync(new GitClient(), repoRoot, ct).ConfigureAwait(false) is { } snapshot)
            baseCommit = snapshot;

        var scout = ResolveScout(request.Scout, settings.Scout.Enabled, race, question);

        // Lead:Explorer: a planned job draws whether a read-only explorer runs before its lead (recorded with its propensity).
        var explorerTrial = ExplorerTrial.Draw(settings.Lead, !skipPlan && !question && race is null, Random.Shared);

        return new JobCreated(
            repoRoot,
            request.Prompt!,
            question ? null : testCommand,
            question ? null : buildCommand,
            allowed,
            baseRef,
            baseCommit,
            planOnly,
            forceClaude,
            skipPlan,
            escalateOnFailure,
            ContinuesFrom: previous?.Id,
            Question: question,
            Decision: decision,
            ContextCut: conversation?.Cut ?? false,
            Issues: issues,
            Advice: advice,
            Review: request.Review == true,
            Race: race,
            PromptTokens: promptTokens,
            ReproTest: reproTest,
            Scout: scout,
            Paired: request.Paired,
            Duel: duel,
            ExplorerTrial: explorerTrial,
            ExecutesPlan: executesPlan && !skipPlan,
            WorkspaceId: validated.WorkspaceId,
            Chat: chat,
            McpServers: request.McpServers,
            Origin: validated.Origin,
            ReviewOff: request.Review == false,
            Kind: question || validated.Kind == JobKinds.Code ? null : validated.Kind,
            Caller: caller,
            TestBase: validated.TestBase,
            TestsMayChange: validated.TestsMayChange,
            Swarm: string.IsNullOrWhiteSpace(request.Swarm) ? null : SwarmModes.Normalize(request.Swarm),
            Profile: request.Profile,
            Approval: request.Approval,
            WebSearch: request.WebSearch == true && (chat || question) && (options?.Value ?? settings).ClaudeWorker.AllowWebSearch,
            VersionOf: string.IsNullOrWhiteSpace(request.VersionOf) ? null : request.VersionOf.Trim());
    }

    /// <summary>The files, decisions and acceptance the request sent for a run without a plan; null when it sent none.</summary>
    private static CallerSpec? CallerOf(CreateJobRequest request)
    {
        static IReadOnlyList<string>? Some(IEnumerable<string>? values) =>
            values?.ToList() is { Count: > 0 } list ? list : null;

        var spec = new CallerSpec(
            Some(request.Files?.Select(ContextPacket.Normalize)),
            Some(request.ContextFiles?.Select(ContextPacket.Normalize)),
            Some(request.Decisions?.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim())),
            string.IsNullOrWhiteSpace(request.Acceptance) ? null : request.Acceptance.Trim());
        return spec == new CallerSpec() ? null : spec;
    }

    /// <summary>
    /// The plan-skip signals of <paramref name="prompt"/> in <paramref name="repoRoot"/>; the repository counts as unknown
    /// when its approved jobs cannot be read.
    /// </summary>
    private async Task<PlanSignals> PlanSignalsAsync(string prompt, string repoRoot, LeadOptions lead, CancellationToken ct)
    {
        var approved = 0;
        if (approvedJobs is not null)
        {
            try
            {
                approved = await approvedJobs.CountAsync(repoRoot, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                approved = 0;
            }
        }
        return PlanHeuristic.Signals(prompt, approved, lead.KnownProjectMinJobs);
    }

    /// <summary>
    /// Whether the job runs a scout before its subtasks: the request wins over the option, and a race or a question
    /// never has one.
    /// </summary>
    internal static bool ResolveScout(bool? requested, bool enabledByDefault, int? race, bool question) =>
        !(race is > 1) && !question && (requested ?? enabledByDefault);

    internal static string? PreviousWorkerOf(JobState? previous) =>
        previous?.Subtasks.LastOrDefault(s => s.Status == SubtaskStatus.Succeeded)?.Worker
        ?? previous?.Routes.LastOrDefault(r => !string.Equals(r.Target, "lead", StringComparison.OrdinalIgnoreCase))?.Route.Worker
        ?? previous?.Decision?.Worker
        ?? previous?.Subtasks.LastOrDefault()?.Worker;

}
