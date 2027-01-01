using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Privacy;
using Capataz.Core.Routing;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public enum CallRole { Route, Lead, Subtask, Repair }

public sealed record PolicyRequest(CallRole Role, string JobId, string? SubtaskId, int Attempt, int Rung,
    string PlannedWorker, string? PlannedModel, string? PlannedEffort, IReadOnlyList<string> AllowedWorkers,
    bool ForceClaude, string PlannedReason, IReadOnlyList<string>? ExcludedWorkers = null, RepairKind? Kind = null,
    bool EscalatedFromDirect = false, string? TraceJobId = null, string? Complexity = null)
{
    /// <summary>The planned worker just ran out of free models in this job: another free one takes the work, or the job pauses.</summary>
    internal FreeLimit? OutOfCalls { get; init; }
}

/// <param name="Value">The expected-value reckoning behind a rung-1 repair choice, when one was made.</param>
public sealed record PolicyChoice(bool Proceed, RouteResolution Route, string? StopReason = null, RepairValue? Value = null);

public interface IModelPolicy
{
    Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct);
}

/// <summary>
/// The single owner of the worker, model and effort of a call, and of whether another attempt happens. Per role:
/// <list type="bullet">
/// <item><see cref="CallRole.Route"/>: replaces a routed worker the Claude call budget cannot afford.</item>
/// <item><see cref="CallRole.Lead"/>: <see cref="PolicyRequest.PlannedWorker"/> is the lead and
/// <see cref="PolicyRequest.AllowedWorkers"/> holds the reserve lead, if any; picks the model of the attempt.</item>
/// <item><see cref="CallRole.Subtask"/>: budget swap or refusal, then the settings of the job's routing decision.</item>
/// <item><see cref="CallRole.Repair"/>: rung 1 (cheap worker) and rung 2 (escalation, under the Claude call limits).
/// After the first attempt of rung 1 the planned worker is the one chosen for the attempt before. A cross-model
/// choice prefers another model family; rung 2 keeps the escalation worker even when the failed one shares its family.</item>
/// </list>
/// A choice with <see cref="PolicyChoice.Proceed"/> false and no stop reason means there is simply no such attempt.
/// </summary>
public sealed class ModelPolicy(
    IEventStore store,
    IOptions<CapatazOptions> options,
    IBudgetGuard budget,
    IWorkerCatalog catalog,
    Capataz.Core.Stats.IRepairStats repairStats,
    IWorkerHealth health,
    IRouteSelector selector,
    IRouteShadowSink shadowSink,
    IFreeQuotaTracker freeQuota) : IModelPolicy
{
    private const string CodexName = "codex";
    private const string DshName = "dsh";
    private const string GeminiName = "gemini";
    private const string OpenRouterName = "openrouter";
    private const string OpenCodeName = "opencode";
    private const string ClaudeName = "claude";
    private const string AnthropicName = AnthropicOptions.ProviderName;

    private readonly CapatazOptions _defaults = new();

    // Claude calls reserved for the repairs of each job; the gate also covers reading the job's log.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, int> _claudeCalls = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JobCreated> _created = new(StringComparer.Ordinal);

    private CapatazOptions Current => options?.Value ?? _defaults;

    public async Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct)
    {
        var choice = await ChooseRouteAsync(request, ct).ConfigureAwait(false);
        // The lead has its own ways out, in LeadSelector.
        if (choice.Proceed && request.Role != CallRole.Lead
            && DataScope.Refusal(choice.Route.Worker, choice.Route.Model) is { } refusal)
            choice = await ReplaceRefusedAsync(request, choice.Route.Worker, refusal, ct).ConfigureAwait(false);
        if (!choice.Proceed || request.Role is not (CallRole.Subtask or CallRole.Repair)
            || FreeCallScope.Current is not { Enforcing: true } scope)
            return choice;
        var route = choice.Route;
        var created = await CreatedAsync(request.JobId).ConfigureAwait(false);
        var decision = created?.Decision;
        // A model the person did not fix is only where the worker starts: it may go on in the others.
        var limits = new FreeLimits();
        limits.Add(request.OutOfCalls is { } spent && Is(route.Worker, request.PlannedWorker) ? spent
            : scope.RouteBalance(Current, route.Worker, decision?.ModelPinned == true ? route.Model : null, freeQuota)
                is { Allowed: false } refused ? refused.Limit : null);
        if (limits.Nearest is null)
            return choice;

        ct.ThrowIfCancellationRequested();
        var probe = request.PlannedReason is RouteReasons.WorkerFallback or RouteReasons.Spread;
        if (catalog is not null && decision?.ModelPinned != true && created?.Race is not > 1 && !probe)
        {
            var automatic = decision?.AutoWorkers == true && created?.Paired is null;
            var names = automatic ? catalog.All.Select(e => e.Name) : request.AllowedWorkers;
            var pool = names.Where(n => !Is(n, route.Worker)
                && request.ExcludedWorkers?.Contains(n, StringComparer.OrdinalIgnoreCase) != true
                && !ReservedWorkers.Blocks(n, Current, request.Complexity ?? decision?.Complexity, request.ForceClaude)).ToList();
            if (pool.Count > 0)
            {
                var tokens = created?.PromptTokens;
                var (eligible, _) = await catalog.EligibleAsync(pool, request.ForceClaude, ct, tokens).ConfigureAwait(false);
                foreach (var entry in eligible.Where(e => !e.Direct && e.Billing == WorkerBilling.Free
                    && (request.Role != CallRole.Repair || e.CheapRepair)
                    && health?.IsAvailable(e.Name) != false && ContextFit.Fits(e, tokens, Current.ContextRouting))
                    .OrderBy(e => e.CostRank).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (scope.RouteBalance(Current, entry.Name, null, freeQuota) is { Allowed: false } outToo)
                    {
                        limits.Add(outToo.Limit);
                        continue;
                    }
                    if (budget is not null && (await budget.CheckWorkerAsync(entry.Name, [entry.Name],
                        request.JobId, request.SubtaskId, request.ForceClaude, ct).ConfigureAwait(false)).Action != BudgetAction.Allow)
                        continue;
                    return Go(request, entry.Name, null, null, RouteReasons.QuotaSwap);
                }
            }
        }
        // A speculative fallback probe must not pause the caller while it still has candidates.
        if (!probe)
        {
            ct.ThrowIfCancellationRequested();
            scope.Stop(limits.Nearest);
            scope.Token.ThrowIfCancellationRequested();
        }
        return Stop(request, limits.Nearest.Detail);
    }

    /// <summary>
    /// The cheapest worker of the job that the privacy level of the repository allows, in place of one it refuses; the call does
    /// not happen when there is none, in a race (each contestant is who it is) or in the escalation.
    /// </summary>
    private async Task<PolicyChoice> ReplaceRefusedAsync(PolicyRequest request, string refused, string why, CancellationToken ct)
    {
        var created = string.IsNullOrEmpty(request.JobId) ? null : await CreatedAsync(request.JobId).ConfigureAwait(false);
        if (catalog is null || created?.Race is > 1 || (request.Role == CallRole.Repair && request.Rung >= 2))
            return Stop(request, why);

        var pool = (created?.Decision?.AutoWorkers == true ? catalog.All.Select(e => e.Name) : request.AllowedWorkers)
            .Where(n => !Is(n, refused) && request.ExcludedWorkers?.Contains(n, StringComparer.OrdinalIgnoreCase) != true
                && !ReservedWorkers.Blocks(n, Current, request.Complexity ?? created?.Decision?.Complexity, request.ForceClaude))
            .ToList();
        var (eligible, _) = await catalog.EligibleAsync(pool, request.ForceClaude, ct, created?.PromptTokens).ConfigureAwait(false);
        foreach (var entry in eligible.Where(e => !e.Direct && (request.Role != CallRole.Repair || e.CheapRepair)).OrderBy(e => e.CostRank))
        {
            if (budget is null || (await budget.CheckWorkerAsync(entry.Name, [entry.Name], request.JobId, request.SubtaskId,
                    request.ForceClaude, ct).ConfigureAwait(false)).Action == BudgetAction.Allow)
                return Go(request, entry.Name, null, null, RouteReasons.Privacy);
        }
        return Stop(request, why);
    }

    private async Task<PolicyChoice> ChooseRouteAsync(PolicyRequest request, CancellationToken ct)
    {
        var choice = await ChooseLegacyAsync(request, ct).ConfigureAwait(false);
        var multi = Current.Router.Multidimensional;
        if (selector is null || !choice.Proceed
            || !(Is(multi.Mode, RoutingModes.Shadow) || Is(multi.Mode, RoutingModes.Active)))
            return choice;
        try
        {
            return await RouteMultidimensionalAsync(request, choice, multi, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The multidimensional selector never breaks the legacy decision.
            return choice;
        }
    }

    private Task<PolicyChoice> ChooseLegacyAsync(PolicyRequest request, CancellationToken ct) => request.Role switch
    {
        CallRole.Route => RouteAsync(request, ct),
        CallRole.Lead => LeadAsync(request, ct),
        CallRole.Subtask => SubtaskAsync(request, ct),
        CallRole.Repair => request.Rung <= 1 ? CheapRepairAsync(request, ct) : EscalationAsync(request, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(request), request.Role, "unknown call role"),
    };

    /// <summary>
    /// Compares the legacy choice with the unified selector. Shadow mode only records the comparison; active mode (for the
    /// actions in <see cref="MultidimensionalRoutingOptions.ActiveActions"/>) takes the selector's worker, model and effort
    /// when the budget still allows it. Rung 2 repairs keep the escalation worker (its Claude call is already reserved).
    /// </summary>
    private async Task<PolicyChoice> RouteMultidimensionalAsync(
        PolicyRequest request, PolicyChoice choice, MultidimensionalRoutingOptions multi, CancellationToken ct)
    {
        var legacy = choice.Route;
        var jobId = string.IsNullOrEmpty(request.JobId) ? null : request.JobId;
        var created = jobId is null ? null : await CreatedAsync(jobId).ConfigureAwait(false);
        var action = ActionOf(request.Role, created);
        // The job the call is recorded under: the router decides before the job is created, so it only names the job
        // for the record (its Claude call never counts against the job's limit).
        var traceJobId = jobId ?? (string.IsNullOrEmpty(request.TraceJobId) ? null : request.TraceJobId);
        var isRepair = request.Role == CallRole.Repair;

        // A model the request named also fixes its worker: another one would not run it. A budget or quota swap, a
        // failover and a repair already left that worker, so they choose freely.
        var pin = request.Role == CallRole.Subtask ? PinOf(created?.Decision) : null;
        var candidates = pin is { Model: not null } && Is(pin.Provider, legacy.Worker)
            ? [legacy.Worker]
            : request.AllowedWorkers
                .Append(request.PlannedWorker).Append(legacy.Worker)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var follow = isRepair || request.Attempt > 1;
        // The repair already left the worker that failed: the selector does not bring it back.
        IReadOnlyList<string>? excluded = isRepair && Current.Repair.CrossModelRung1 && NeedsAnotherWorker(request.Kind)
                       && !Is(legacy.Worker, request.PlannedWorker)
            ? [.. request.ExcludedWorkers ?? [], request.PlannedWorker]
            : request.ExcludedWorkers;
        var req = new RouteSelectionRequest(action, created?.RepoPath ?? "", candidates, request.ForceClaude, created?.PromptTokens,
            request.Attempt,
            follow ? request.PlannedWorker : null,
            follow ? request.PlannedModel : null,
            follow ? request.PlannedEffort : null,
            isRepair ? Family(Entry(request.PlannedWorker), request.PlannedModel) : null,
            excluded, Complexity: request.Complexity ?? created?.Decision?.Complexity, Pin: pin);

        if (!(Is(multi.Mode, RoutingModes.Active) && multi.IsActiveFor(action)))
        {
            var seen = await RouteShadow.TryRecordAsync(selector, shadowSink, req, traceJobId, request.SubtaskId,
                legacy.Worker, legacy.Model, legacy.Effort, false, ct).ConfigureAwait(false);
            return seen is null
                ? choice
                : choice with { Route = Annotate(legacy, req, seen, traceJobId, request.SubtaskId) };
        }

        RouteSelectionResult result;
        try
        {
            result = await selector!.SelectAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return choice;
        }

        var route = legacy;
        var applied = false;
        if (result.Found && result.Selected is { } sel && !(isRepair && request.Rung >= 2)
            && !LeadOutsideCatalog(request, legacy, result))
        {
            var sameProvider = Is(sel.Provider, legacy.Worker);
            var model = sel.Model ?? (sameProvider ? legacy.Model : null);
            var effort = sel.Effort ?? (sameProvider ? legacy.Effort : null);
            var changed = !sameProvider || !Is(model, legacy.Model) || !Is(effort, legacy.Effort);
            if (!changed)
                applied = true;
            else if (!(isRepair && Is(sel.Provider, ClaudeName))
                     && await BudgetAllowsAsync(request, sel.Provider, ct).ConfigureAwait(false))
            {
                var crossFamily = isRepair
                    && !Is(Family(sel.Entry, model), Family(Entry(request.PlannedWorker), request.PlannedModel));
                var reason = crossFamily ? RouteReasons.CrossModelRepair
                    : isRepair && sameProvider ? legacy.Reason
                    : RouteReasons.Router;
                route = legacy with { Worker = sel.Provider, Model = model, Effort = effort, Reason = reason };
                applied = true;
            }
        }

        var comparison = RouteShadow.Compare(req, result, traceJobId, request.SubtaskId,
            legacy.Worker, legacy.Model, legacy.Effort, applied);
        if (shadowSink is not null)
        {
            try
            {
                await shadowSink.RecordAsync(comparison, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Recording is best effort.
            }
        }

        return choice with
        {
            Route = route with { Action = comparison.Action, ShadowPrice = comparison.ShadowPrice, Top = comparison.Top },
        };
    }

    /// <summary>
    /// A lead is not always a worker of the catalog (a Gemini lead with the gemini worker disabled): when the selector
    /// could not weigh the legacy lead at all, it is not asked to replace it. An open circuit or a spent quota still
    /// lets the reserve lead in.
    /// </summary>
    public static bool LeadOutsideCatalog(PolicyRequest request, RouteResolution legacy, RouteSelectionResult result) =>
        request.Role == CallRole.Lead
        && !result.Ranked.Any(r => Is(r.Candidate.Provider, legacy.Worker))
        && !result.Excluded.Any(e => Is(e.Name, legacy.Worker)
                                     && (WorkerExclusions.IsQuota(e.Reason) || e.Reason is WorkerExclusions.CircuitOpen or WorkerExclusions.Budget));

    /// <summary>
    /// The action of a call: a worker run of a question job answers it and one of a job without a plan is direct, so
    /// they take those policies rather than the subtask's.
    /// </summary>
    public static RouteAction ActionOf(CallRole role, JobCreated? created) =>
        role == CallRole.Subtask && created is not null
            ? created.Question ? RouteAction.Answer : created.SkipPlan && created.Caller?.Plan is null ? RouteAction.Direct : RouteAction.Subtask
            : RouteActions.From(role);

    /// <summary>The model and effort the request of the job named; null when it named none.</summary>
    private static RoutePin? PinOf(RouteDecision? decision) =>
        decision is { ModelPinned: true } or { EffortPinned: true }
            ? new RoutePin(decision.Worker, decision.ModelPinned ? decision.Model : null, decision.EffortPinned ? decision.Effort : null)
            : null;

    private static RouteResolution Annotate(
        RouteResolution route, RouteSelectionRequest req, RouteSelectionResult result, string? jobId, string? subtaskId)
    {
        var c = RouteShadow.Compare(req, result, jobId, subtaskId, route.Worker, route.Model, route.Effort, false);
        return route with { Action = c.Action, ShadowPrice = c.ShadowPrice, Top = c.Top };
    }

    /// <summary>The current budget rules still apply to the worker the selector chose.</summary>
    private async Task<bool> BudgetAllowsAsync(PolicyRequest request, string worker, CancellationToken ct)
    {
        if (budget is null)
            return true;
        var jobId = string.IsNullOrEmpty(request.JobId) ? null : request.JobId;
        if (Is(worker, ClaudeName) && request.Role is CallRole.Route or CallRole.Lead)
        {
            var call = await budget.CheckClaudeCallAsync(jobId, request.ForceClaude, ct).ConfigureAwait(false);
            return call.Action != BudgetAction.Refuse;
        }

        var decision = await budget.CheckWorkerAsync(
            worker, request.AllowedWorkers, jobId, request.SubtaskId, request.ForceClaude, ct).ConfigureAwait(false);
        return decision.Action == BudgetAction.Allow && Is(decision.Worker, worker);
    }

    /// <summary>Uses `codex` when the budget has no Claude call left for the worker after the routing call.</summary>
    private async Task<PolicyChoice> RouteAsync(PolicyRequest request, CancellationToken ct)
    {
        var unchanged = Go(request, request.PlannedWorker, request.PlannedModel, request.PlannedEffort, request.PlannedReason);
        if (budget is null || request.ForceClaude || !Entry(request.PlannedWorker).Direct)
            return unchanged;
        // `codex` may be out because of its own quota; `dsh` has none.
        var others = request.AllowedWorkers.Where(w => !Entry(w).Direct && Entry(w).Enabled).ToList();
        var other = others.FirstOrDefault(w => Is(w, CodexName))
            ?? others.FirstOrDefault(w => Is(w, DshName))
            ?? others.FirstOrDefault();
        if (other is null)
            return unchanged;

        var status = await budget.GetStatusAsync(null, ct).ConfigureAwait(false);
        // The routing call is only recorded with the job, so it is added here.
        var refused = status.ClaudeCallsToday + 1 >= status.ClaudeCallsPerDay
            || status.ClaudeCallsThisWeek + 1 >= status.ClaudeCallsPerWeek;
        if (!refused)
            return unchanged;

        var effort = Entry(other).Efforts.FirstOrDefault(e => Is(e, request.PlannedEffort?.Trim()));
        return Go(request, other, null, effort, RouteReasons.BudgetSwap);
    }

    private async Task<PolicyChoice> LeadAsync(PolicyRequest request, CancellationToken ct)
    {
        var lead = Current.Lead;
        // A lead of another provider never gets a Claude model name.
        var other = Is(request.PlannedWorker, CodexName) || Is(request.PlannedWorker, DshName) || Is(request.PlannedWorker, GeminiName)
            || Is(request.PlannedWorker, OpenRouterName) || Is(request.PlannedWorker, OpenCodeName);
        // The Anthropic API is billed to its key: it has models of its own and never uses the calls of the subscription.
        var isAnthropic = Is(request.PlannedWorker, AnthropicName);
        // Any lead not named above counts as Claude.
        var isClaude = !other && !isAnthropic;
        var tiered = other && ModelTiers.IsAutoEnabled(request.PlannedWorker, Current) && !LeadModelConfigured(request.PlannedWorker);
        // Without a complexity the other leads keep their own model, on every attempt.
        var autoTier = isAnthropic ? Current.Anthropic.AutoSelectModel
            : tiered && !string.IsNullOrWhiteSpace(request.Complexity);
        var planned = request with
        {
            PlannedModel = isClaude ? request.PlannedModel ?? lead.Model
                : autoTier ? request.PlannedModel ?? PlanTier(request, 1).Model
                : isAnthropic || tiered ? request.PlannedModel
                : null,
        };

        // The lead is out (circuit open, quota): the reserve lead takes the attempt, on any attempt, instead of
        // escalating to a provider that only adds cost.
        if (health is not null && !health.IsAvailable(request.PlannedWorker))
        {
            var reserve = request.AllowedWorkers.FirstOrDefault(w =>
                !Is(w, request.PlannedWorker) && Entry(w).Enabled && health.IsAvailable(w)
                && !ReservedWorkers.Blocks(w, Current, request.Complexity, request.ForceClaude));
            if (reserve is not null && (!Is(reserve, ClaudeName) || budget is null
                || (await budget.CheckClaudeCallAsync(request.JobId, request.ForceClaude, ct).ConfigureAwait(false)).Action != BudgetAction.Refuse))
                return Go(planned, reserve, null, null, RouteReasons.LeadFallback);
        }

        // Optional provider cascade: cheap lead on attempt 1 -> escalation provider on attempt > 1 or prior failure.
        var escProvider = lead.EscalationProvider?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(escProvider)
            && !Is(escProvider, request.PlannedWorker)
            && !ReservedWorkers.Blocks(escProvider, Current, request.Complexity, request.ForceClaude)
            && (request.Attempt > 1 || (request.EscalatedFromDirect && lead.EscalatePriorFailure)))
        {
            var escIsClaude = Is(escProvider, ClaudeName);
            var escAllowed = true;
            if (escIsClaude && budget is not null)
            {
                var check = await budget.CheckClaudeCallAsync(request.JobId, request.ForceClaude, ct).ConfigureAwait(false);
                escAllowed = check.Action != BudgetAction.Refuse;
            }
            if (escAllowed)
            {
                var escModel = escIsClaude ? lead.Model : null;
                return Go(planned, escProvider, escModel, request.PlannedEffort, RouteReasons.EscalationProvider);
            }
        }

        // Only a call to Claude is gated by the budget.
        if (budget is not null && isClaude)
        {
            var decision = await budget.CheckClaudeCallAsync(request.JobId, request.ForceClaude, ct).ConfigureAwait(false);
            if (decision.Action == BudgetAction.Refuse)
            {
                // The reserve lead picks its own model.
                return request.AllowedWorkers.Count == 0
                    ? Stop(planned, decision.Reason ?? JobScheduler.BudgetExceeded)
                    : Go(planned, request.AllowedWorkers[0], null, null, RouteReasons.LeadFallback);
            }
        }

        if (autoTier && (request.PlannedModel is null || request.Attempt > 1))
        {
            var pick = PlanTier(request, request.Attempt);
            var stronger = request.Attempt > 1 && !Is(pick.Model, planned.PlannedModel);
            return Go(planned, request.PlannedWorker, pick.Model,
                request.Attempt > 1 ? pick.Effort : request.PlannedEffort ?? pick.Effort,
                stronger ? RouteReasons.EscalationModel : request.PlannedReason);
        }

        var escalate = isClaude && request.Attempt > 1 && lead.EscalationModel is not null;
        return Go(planned, request.PlannedWorker, escalate ? lead.EscalationModel : planned.PlannedModel, request.PlannedEffort,
            escalate ? RouteReasons.EscalationModel : request.PlannedReason);
    }

    /// <summary>The tier of the planned lead on an attempt.</summary>
    private TierChoice PlanTier(PolicyRequest request, int attempt) =>
        ModelTiers.Pick(request.PlannedWorker, ModelTaskKind.Plan, request.Complexity, attempt, Current);

    /// <summary>
    /// The configuration names the model of this lead, so no tier replaces it. The dsh lead always has a model: only one
    /// other than the default counts.
    /// </summary>
    private bool LeadModelConfigured(string name) =>
        Is(name, CodexName) ? !string.IsNullOrWhiteSpace(Current.Lead.CodexModel)
        : Is(name, GeminiName) ? !string.IsNullOrWhiteSpace(Current.Lead.GeminiModel)
        : Is(name, DshName) && !string.IsNullOrWhiteSpace(Current.Lead.DshModel)
            && !Is(Current.Lead.DshModel.Trim(), _defaults.Lead.DshModel);

    /// <summary>
    /// The model and effort of a repair with the automatic choice on: by the Anthropic API, and by gemini, codex or dsh
    /// when the complexity is known; nulls (the worker's own settings) otherwise.
    /// </summary>
    private (string? Model, string? Effort) RepairTier(PolicyRequest request, string worker, ModelTaskKind rung)
    {
        var tiered = Is(worker, AnthropicName)
            || (Is(worker, GeminiName) || Is(worker, CodexName) || Is(worker, DshName)) && !string.IsNullOrWhiteSpace(request.Complexity);
        if (!tiered || !ModelTiers.IsAutoEnabled(worker, Current))
            return (null, null);
        var pick = ModelTiers.Pick(worker, rung, request.Complexity, request.Attempt, Current);
        return (pick.Model, pick.Effort);
    }

    private async Task<PolicyChoice> SubtaskAsync(PolicyRequest request, CancellationToken ct)
    {
        var worker = request.PlannedWorker;
        var reason = request.PlannedReason;
        if (budget is not null)
        {
            var decision = await budget.CheckWorkerAsync(
                worker, request.AllowedWorkers, request.JobId, request.SubtaskId, request.ForceClaude, ct).ConfigureAwait(false);
            if (decision.Action == BudgetAction.Refuse)
                return Stop(request, decision.Reason ?? JobScheduler.BudgetExceeded);
            if (decision.Action == BudgetAction.Swap)
            {
                worker = decision.Worker;
                reason = RouteReasons.BudgetSwap;
            }
        }

        // The worker's real quota ran out since the job was routed: another one takes the subtask, or the job stops.
        if (await QuotaSpentAsync(request, worker, ct).ConfigureAwait(false))
        {
            var alt = await PickQuotaSwapAsync(request, worker, ct).ConfigureAwait(false);
            if (alt is null)
                return Stop(request, QuotaStopReason(worker));
            worker = alt;
            reason = RouteReasons.QuotaSwap;
        }

        // The decision's model and effort belong to the worker it chose; checked after a budget or quota swap.
        var created = await CreatedAsync(request.JobId).ConfigureAwait(false);
        var route = created?.Decision;
        (string? Model, string? Effort) SettingsOf(string name) =>
            route is not null && Is(route.Worker, name) ? (route.Model, route.Effort)
            : Is(name, request.PlannedWorker) ? (request.PlannedModel, request.PlannedEffort)
            : (null, null);

        var planned = SettingsOf(request.PlannedWorker);
        var chosen = SettingsOf(worker);
        // The router's model is only a guess: the tier of the task replaces it unless the request named the model.
        // Only the Anthropic API gets a tier without a complexity too.
        var complexity = route?.Complexity ?? request.Complexity;
        if (route?.ModelPinned != true && ModelTiers.IsAutoEnabled(worker, Current)
            && (Is(worker, AnthropicName) || !string.IsNullOrWhiteSpace(complexity)))
        {
            var kind = ActionOf(CallRole.Subtask, created) switch
            {
                RouteAction.Answer => ModelTaskKind.Answer,
                RouteAction.Direct => ModelTaskKind.Direct,
                _ => ModelTaskKind.Subtask,
            };
            var pick = ModelTiers.Pick(worker, kind, complexity, request.Attempt, Current);
            chosen = (pick.Model ?? chosen.Model, route?.EffortPinned == true ? chosen.Effort : pick.Effort ?? chosen.Effort);
        }
        return Go(request with { PlannedModel = planned.Model, PlannedEffort = planned.Effort },
            worker, chosen.Model, chosen.Effort, reason);
    }

    /// <summary>
    /// The worker's real quota is spent. Only for a job whose workers the router chose: workers named in the request
    /// stay as asked (the job then fails or waits on its own).
    /// </summary>
    private async Task<bool> QuotaSpentAsync(PolicyRequest request, string worker, CancellationToken ct)
    {
        if (catalog is null || string.IsNullOrEmpty(request.JobId)
            || (await JobDecisionAsync(request.JobId).ConfigureAwait(false))?.AutoWorkers != true)
            return false;
        try
        {
            var promptTokens = await JobPromptTokensAsync(request.JobId).ConfigureAwait(false);
            var (_, excluded) = await catalog.EligibleAsync([worker], request.ForceClaude, ct, promptTokens).ConfigureAwait(false);
            return excluded.Any(x => Is(x.Name, worker) && x.Reason == WorkerExclusions.QuotaExhausted);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not knowing the quota never stops a call.
            return false;
        }
    }

    /// <summary>
    /// The first eligible worker of the catalog's ranking that is not direct and fits the prompt, other than the one
    /// whose quota is spent; null when there is none.
    /// </summary>
    private async Task<string?> PickQuotaSwapAsync(PolicyRequest request, string spent, CancellationToken ct)
    {
        if (catalog is null)
            return null;
        var skip = new HashSet<string>(request.ExcludedWorkers ?? [], StringComparer.OrdinalIgnoreCase) { spent };
        var complexity = await ComplexityAsync(request).ConfigureAwait(false);
        var pool = catalog.All.Select(e => e.Name)
            .Where(n => !skip.Contains(n) && !ReservedWorkers.Blocks(n, Current, complexity, request.ForceClaude)).ToList();
        if (pool.Count == 0)
            return null;

        var promptTokens = await JobPromptTokensAsync(request.JobId).ConfigureAwait(false);
        var (eligible, _) = await catalog.EligibleAsync(pool, request.ForceClaude, ct, promptTokens).ConfigureAwait(false);
        var lead = Current.Lead;
        return ProviderRanking.Rank(
                eligible.Where(e => !e.Direct && !skip.Contains(e.Name)
                                    && health?.IsAvailable(e.Name) != false
                                    && ContextFit.Fits(e, promptTokens, Current.ContextRouting)),
                new RankContext(DshPrice: lead.DshPrice, At: DateTimeOffset.UtcNow, Health: health, PlanSkipSignals: lead.PlanSkipSignals,
                    // A worker for simple tasks was not the choice (or is the one spent): it comes last.
                    Simple: false, Order: Current.Router.OrderFor(false), LeadIsFree: LeadIsFree()))
            .FirstOrDefault()?.Name;
    }

    /// <summary>True when the configured lead is a free-tier worker (a Gemini lead with <c>FreeTierOnly</c> on, for example).</summary>
    private bool LeadIsFree() =>
        catalog is not null && catalog.Get(Current.Lead.Provider).Billing == WorkerBilling.Free;

    private static string QuotaStopReason(string worker) =>
        $"a cota de {worker} esgotou e nenhum outro worker elegível pôde assumir a chamada";

    /// <summary>
    /// Rung 1: the cheap worker (<c>Repair.Rung1Worker</c> or the worker that failed), plus optional cross-model fallback.
    /// From the first attempt, no changes and the step limit go to another worker (another model family first) and failing
    /// integration tests to another model family.
    /// </summary>
    private async Task<PolicyChoice> CheapRepairAsync(PolicyRequest request, CancellationToken ct)
    {
        var repair = Current.Repair;
        if (repair.Rung1Attempts <= 0)
            return Stop(request, null);

        var excluded = request.ExcludedWorkers is { Count: > 0 }
            ? new HashSet<string>(request.ExcludedWorkers, StringComparer.OrdinalIgnoreCase)
            : null;

        if (request.Attempt > repair.Rung1Attempts)
        {
            if (!repair.CrossModelRung1 || catalog is null || request.Attempt != repair.Rung1Attempts + 1)
                return Stop(request, null);

            var skip = excluded is not null
                ? new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            skip.Add(request.PlannedWorker);

            var alt = await PickCrossModelAsync(request, skip, ct).ConfigureAwait(false);
            return alt is not null
                ? await CheckAndGoAsync(request, alt, RouteReasons.CrossModelRepair, ct, pool: [alt]).ConfigureAwait(false)
                : Stop(request, null);
        }

        // Later attempts keep the worker of the one before, which may come from a budget swap.
        var worker = request.Attempt == 1 && !string.IsNullOrWhiteSpace(repair.Rung1Worker)
            ? repair.Rung1Worker!
            : request.PlannedWorker;
        var reason = request.PlannedReason;

        // Whoever wrote one of the sides of a conflict tends to keep its own: another worker resolves it, when there is one.
        if (request is { Attempt: 1, Kind: RepairKind.IntegrationConflict } && excluded?.Contains(worker) == true
            && repair.CrossModelRung1 && catalog is not null
            && await PickCrossModelAsync(request, [.. excluded], ct).ConfigureAwait(false) is { } neutral)
            return await CheckAndGoAsync(request, neutral, RouteReasons.CrossModelRepair, ct, pool: [neutral]).ConfigureAwait(false);

        if (request.Attempt == 1 && repair.CrossModelRung1 && catalog is not null)
        {
            // The worker that failed would repeat itself: any other one takes the attempt, after Claude too.
            var repeats = NeedsAnotherWorker(request.Kind) && Is(worker, request.PlannedWorker);
            // The same family tends to fail the same way here. A configured worker of another family is already enough.
            // Not after Claude, which has no cheap rung: its other failures keep going straight to the escalation.
            var sameFamily = (NeedsAnotherWorker(request.Kind) || request.Kind == RepairKind.IntegrationTest)
                && (!Is(worker, ClaudeName) || Profiles.IsClaudeOnly(Current))
                && Is(Family(catalog.Get(worker)), Family(catalog.Get(request.PlannedWorker), request.PlannedModel));
            if (repeats || sameFamily)
            {
                var skip = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase) { request.PlannedWorker };
                var alt = await PickCrossModelAsync(request, skip, ct, otherFamilyOnly: !repeats).ConfigureAwait(false);
                if (alt is not null)
                    return await CheckAndGoAsync(request, alt, RouteReasons.CrossModelRepair, ct, pool: [alt]).ConfigureAwait(false);
            }
        }

        // The recent repairs say this worker does not fix this kind of failure: another one takes the attempt, and
        // without another the rung is skipped.
        var history = await RepairHistoryAsync(ct).ConfigureAwait(false);
        var repo = await RepoOfAsync(request.JobId).ConfigureAwait(false);
        if (NotWorth(history, worker, TriggerOf(request.Kind), repo) is { } notWorth)
        {
            var skip = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase) { worker };
            var alt = repair.CrossModelRung1 && catalog is not null
                ? await PickCrossModelAsync(request, skip, ct).ConfigureAwait(false)
                : null;
            return alt is not null
                ? await CheckAndGoAsync(request, alt, RouteReasons.CrossModelRepair, ct, pool: [alt]).ConfigureAwait(false)
                : Stop(request, notWorth);
        }

        // Going straight to the escalation is worth more than trying this worker first: another cheap worker that is
        // worth trying takes the attempt, else the rung is skipped. The numbers go with the choice, for the log.
        var value = ExpectedValue(history, worker, TriggerOf(request.Kind), repo);
        if (value is { SkipRung1: true })
        {
            var skip = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase) { worker };
            var alt = repair.CrossModelRung1 && catalog is not null
                ? await PickCrossModelAsync(request, skip, ct).ConfigureAwait(false)
                : null;
            var altValue = alt is null ? null : ExpectedValue(history, alt, TriggerOf(request.Kind), repo);
            return alt is not null && altValue is not { SkipRung1: true }
                ? await CheckAndGoAsync(request, alt, RouteReasons.CrossModelRepair, ct, pool: [alt], value: altValue).ConfigureAwait(false)
                : Stop(request, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"escalating is worth US$ {value.Escalate:0.00}, more than the US$ {value.TryRung1:0.00} of trying {worker} first"), value);
        }

        if (excluded is not null && excluded.Contains(worker) && repair.CrossModelRung1 && catalog is not null)
        {
            var skip = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase) { worker };
            var alt = await PickCrossModelAsync(request, skip, ct).ConfigureAwait(false);
            if (alt is not null)
                return await CheckAndGoAsync(request, alt, RouteReasons.CrossModelRepair, ct, pool: [alt]).ConfigureAwait(false);
        }

        // Another worker fixes this kind of failure clearly more often than the planned one: it takes the first attempt.
        // A rung 1 worker the user configured stays.
        if (request.Attempt == 1 && repair.CrossModelRung1 && catalog is not null
            && string.IsNullOrWhiteSpace(repair.Rung1Worker) && !Is(worker, ClaudeName))
        {
            var skip = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase) { worker };
            var alt = await PickCrossModelAsync(request, skip, ct).ConfigureAwait(false);
            if (alt is not null && history.ClearlyBetter(alt, worker, TriggerOf(request.Kind), repo))
                return await CheckAndGoAsync(request, alt, RouteReasons.CrossModelRepair, ct, pool: [alt]).ConfigureAwait(false);
        }

        return await CheckAndGoAsync(request, worker, reason, ct, value: value).ConfigureAwait(false);
    }

    private async Task<PolicyChoice> CheckAndGoAsync(
        PolicyRequest request, string worker, string reason, CancellationToken ct, IReadOnlyList<string>? pool = null,
        RepairValue? value = null)
    {
        // Claude never takes rung 1 (it stops below), so only another worker is checked for a spent quota.
        if (!Is(worker, ClaudeName) && await QuotaSpentAsync(request, worker, ct).ConfigureAwait(false))
        {
            var skip = new HashSet<string>(request.ExcludedWorkers ?? [], StringComparer.OrdinalIgnoreCase) { worker };
            var alt = await PickCrossModelAsync(request, skip, ct).ConfigureAwait(false);
            if (alt is null)
                return Stop(request, QuotaStopReason(worker));
            worker = alt;
            reason = RouteReasons.QuotaSwap;
            pool = [alt];
        }

        if (budget is not null)
        {
            var decision = await budget.CheckWorkerAsync(
                worker, pool ?? request.AllowedWorkers, request.JobId, request.SubtaskId, request.ForceClaude, ct).ConfigureAwait(false);
            if (decision.Action == BudgetAction.Refuse)
                return Stop(request, decision.Reason ?? JobScheduler.BudgetExceeded);
            if (decision.Action == BudgetAction.Swap)
            {
                worker = decision.Worker;
                reason = RouteReasons.BudgetSwap;
            }
        }

        // Claude is never the cheap worker: it only repairs on rung 2, under the Claude call limits.
        if (Is(worker, ClaudeName))
        {
            // Only in the claude-only profile does Claude take rung 1, with its own (cheap) model and effort.
            if (!Profiles.IsClaudeOnly(Current))
                return Stop(request, null);
            var repair = Current.Repair;
            return Go(request, worker, repair.ClaudeRung1Model, repair.ClaudeRung1Effort, reason) with { Value = value };
        }

        var tier = RepairTier(request, worker, ModelTaskKind.RepairRung1);
        return Go(request, worker, tier.Model, tier.Effort, reason) with { Value = value };
    }

    /// <summary>
    /// The cheapest repair worker outside <paramref name="skip"/>, those of another model family than the planned
    /// worker first; with <paramref name="otherFamilyOnly"/>, only those.
    /// </summary>
    private async Task<string?> PickCrossModelAsync(
        PolicyRequest request, HashSet<string> skip, CancellationToken ct, bool otherFamilyOnly = false)
    {
        if (catalog is null)
            return null;

        // Cross-model repair expands to the full catalog only when the job's workers were auto-selected;
        // explicit AllowedWorkers (and jobs without an auto-routed decision) stay constrained to AllowedWorkers.
        var decision = await JobDecisionAsync(request.JobId).ConfigureAwait(false);
        var pool = decision?.AutoWorkers == true || request.AllowedWorkers.Count == 0
            ? catalog.All.Select(e => e.Name)
                .Where(n => !ReservedWorkers.Blocks(n, Current, request.Complexity ?? decision?.Complexity, request.ForceClaude)).ToList()
            : request.AllowedWorkers.ToList();
        if (pool.Count == 0)
            return null;

        var promptTokens = await JobPromptTokensAsync(request.JobId).ConfigureAwait(false);
        var (eligible, _) = await catalog.EligibleAsync(pool, request.ForceClaude, ct, promptTokens).ConfigureAwait(false);
        var failed = Family(catalog.Get(request.PlannedWorker), request.PlannedModel);
        var history = await RepairHistoryAsync(ct).ConfigureAwait(false);
        var trigger = TriggerOf(request.Kind);
        var repo = await RepoOfAsync(request.JobId).ConfigureAwait(false);
        var claudeOnly = Profiles.IsClaudeOnly(Current);
        var plannedLast = Current.Repair.CrossModelRung1 && NeedsAnotherWorker(request.Kind);
        return eligible
            .Where(e => ContextFit.Fits(e, promptTokens, Current.ContextRouting))
            .Where(e => !e.Direct && (claudeOnly || !Is(e.Name, ClaudeName)) && (e.CheapRepair || claudeOnly && Is(e.Name, ClaudeName)) && !skip.Contains(e.Name))
            .Where(e => !otherFamilyOnly || !Is(Family(e), failed))
            .Where(e => NotWorth(history, e.Name, trigger, repo) is null)
            .OrderBy(e => plannedLast && Is(e.Name, request.PlannedWorker))
            .ThenBy(e => Is(Family(e), failed))
            // With a history, the lowest expected cost per working repair; without one this is the rank's order.
            .ThenBy(e => history.Arms.Count > 0 ? history.CostPerSuccess(e.Name, trigger, NominalCost(e.Name), repo) : 0)
            .ThenBy(e => e.CostRank)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => e.Name)
            .FirstOrDefault();
    }

    private static string Family(WorkerEntry entry, string? model = null) => ModelFamilies.Of(entry, model);

    /// <summary>Rung 2: the escalation worker, limited per job by the budget and by <c>Repair.MaxClaudeCalls</c>.</summary>
    private async Task<PolicyChoice> EscalationAsync(PolicyRequest request, CancellationToken ct)
    {
        var repair = Current.Repair;
        if (request.Attempt > repair.Rung2Attempts)
            return Stop(request, null);
        if (ReservedWorkers.Blocks(request.PlannedWorker, Current, await ComplexityAsync(request).ConfigureAwait(false), request.ForceClaude))
            return Stop(request, $"{request.PlannedWorker} is kept for complex tasks (Router:ComplexOnly)");
        // A stronger worker that saved the run would be counted as the arm's own success.
        if (await CreatedAsync(request.JobId).ConfigureAwait(false) is { Paired: { } paired } && paired.Arm != GoldenService.Arm
            && !request.AllowedWorkers.Contains(request.PlannedWorker, StringComparer.OrdinalIgnoreCase))
            return Stop(request, $"{request.PlannedWorker} is not a worker of the arm {paired.Arm}");

        // Without a login the call would be refused: it is not worth one of the job's Claude calls.
        if (Is(request.PlannedWorker, ClaudeName) && health is not null && !health.IsAvailable(ClaudeName)
            && WorkerFailures.SaysLoginExpired(health.GetStatus(ClaudeName).LastFailureReason))
            return Stop(request, WorkerFailures.ClaudeLoginExpired);

        // Before any Claude call is reserved or counted. Claude is the last rung: a run of failures in the history
        // never cuts it (only the cost against solving by hand does).
        var history = await RepairHistoryAsync(ct).ConfigureAwait(false);
        var repo = await RepoOfAsync(request.JobId).ConfigureAwait(false);
        if (NotWorth(history, request.PlannedWorker, TriggerOf(request.Kind), repo,
                ignoreFailRate: Is(request.PlannedWorker, ClaudeName)) is { } notWorth)
            return Stop(request, notWorth);

        if (budget is not null)
        {
            var decision = await budget.CheckClaudeCallAsync(request.JobId, request.ForceClaude, ct).ConfigureAwait(false);
            if (decision.Action == BudgetAction.Refuse)
                return Stop(request, decision.Reason ?? JobScheduler.BudgetExceeded);
        }

        var (model, effort) = Profiles.IsClaudeOnly(Current) && Is(request.PlannedWorker, ClaudeName)
            ? (repair.ClaudeRung2Model, repair.ClaudeRung2Effort)
            : RepairTier(request, request.PlannedWorker, ModelTaskKind.RepairRung2);
        return await TryReserveClaudeCallAsync(request.JobId, repair.MaxClaudeCalls, ct).ConfigureAwait(false)
            ? Go(request, request.PlannedWorker, model, effort, request.PlannedReason)
            : Stop(request, $"the job's limit of {repair.MaxClaudeCalls} Claude repair calls is exhausted");
    }

    /// <summary>
    /// The calls already used are the larger of the escalated repairs in the job's log, which survive a restart, and the
    /// reservations of this process, which cover parallel repairs whose event is not written yet.
    /// </summary>
    private async Task<bool> TryReserveClaudeCallAsync(string jobId, int max, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var logged = 0;
            if (store is not null)
            {
                var events = await store.ReadAsync(jobId, 0, ct).ConfigureAwait(false);
                logged = events.Count(e => e.Type == JobEventTypes.RepairStarted && e.GetPayload<RepairStarted>().Rung == 2);
            }

            var used = Math.Max(logged, _claudeCalls.GetValueOrDefault(jobId));
            if (used >= max)
                return false;
            _claudeCalls[jobId] = used + 1;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The routing decision saved with the job; null without one.</summary>
    private async Task<RouteDecision?> JobDecisionAsync(string jobId) =>
        (await CreatedAsync(jobId).ConfigureAwait(false))?.Decision;

    private async Task<string?> ComplexityAsync(PolicyRequest request) =>
        request.Complexity ?? (await JobDecisionAsync(request.JobId).ConfigureAwait(false))?.Complexity;

    /// <summary>The prompt size estimated when the job was created; null without one.</summary>
    private async Task<int?> JobPromptTokensAsync(string jobId) =>
        (await CreatedAsync(jobId).ConfigureAwait(false))?.PromptTokens;

    /// <summary>
    /// The job's <c>job.created</c> payload (it is not always the first event: <c>job.accepted</c> may come before it).
    /// It never changes, so it is read once per job; a job that has none yet is read again next time.
    /// </summary>
    private async Task<JobCreated?> CreatedAsync(string jobId)
    {
        if (store is null)
            return null;
        if (_created.TryGetValue(jobId, out var cached))
            return cached;
        var events = await store.ReadAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        var created = events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>();
        if (created is not null)
            _created[jobId] = created;
        return created;
    }

    /// <summary>The repository of the job, to read its own repair history; null when unknown.</summary>
    private async Task<string?> RepoOfAsync(string jobId) =>
        (await CreatedAsync(jobId).ConfigureAwait(false))?.RepoPath;

    private WorkerEntry Entry(string name) => catalog?.Get(name) ?? WorkerDefaults.Resolve(name, Current);

    /// <summary>
    /// The subtask ended without changes, in a loop or at the step limit: its worker would likely do the same again, so the
    /// repair goes to another one while there is one (with <c>Repair.CrossModelRung1</c>).
    /// </summary>
    public static bool NeedsAnotherWorker(RepairKind? kind) => kind is RepairKind.SubtaskNoChanges or RepairKind.SubtaskMaxSteps;

    /// <summary>The trigger a repair of this kind is recorded with (see <see cref="RepairEngine"/>).</summary>
    public static string TriggerOf(RepairKind? kind) => kind switch
    {
        RepairKind.IntegrationConflict => "merge_conflict",
        RepairKind.IntegrationTest => "test_failed",
        RepairKind.SubtaskNoChanges => "no_changes",
        RepairKind.SubtaskMaxSteps => WorkerFailures.MaxSteps,
        RepairKind.CriticFeedback => "critic_feedback",
        RepairKind.CheckFindings => "check_findings",
        RepairKind.VisualFeedback => "visual_feedback",
        _ => "build_failed",
    };

    private async Task<Capataz.Core.Stats.RepairHistory> RepairHistoryAsync(CancellationToken ct)
    {
        if (repairStats is null || !Current.Repair.ByCostPerSuccess)
            return Capataz.Core.Stats.RepairHistory.Empty;
        try
        {
            return await repairStats.GetAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Capataz.Core.Stats.RepairHistory.Empty;
        }
    }

    /// <summary>A subscription reports no cost: its rank stands in for it (rank 20 = US$ 0.20).</summary>
    private double NominalCost(string worker) => (catalog?.Get(worker).CostRank ?? 50) / 100d;

    /// <summary>Why this repair attempt is not worth making; null when it is.</summary>
    private string? NotWorth(Capataz.Core.Stats.RepairHistory history, string worker, string trigger, string? repo = null,
        bool ignoreFailRate = false)
    {
        if (!ignoreFailRate && history.CrediblyFails(worker, trigger, repo))
            return $"repairs by {worker} after {trigger} rarely work in the recent history";
        var hand = Current.Repair.HandCostUsd;
        if (hand > 0 && history.Arms.Count > 0
            && history.CostPerSuccess(worker, trigger, NominalCost(worker), repo) is var cost && cost > hand)
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"a working repair by {worker} after {trigger} is expected to cost US$ {cost:0.00}, above the US$ {hand:0.00} of solving it by hand");
        return null;
    }

    /// <summary>
    /// The expected value of trying <paramref name="worker"/> on rung 1 against escalating at once; null without a value
    /// for a fixed task (<c>Repair.HandCostUsd</c>) or without a repair history, when rung 1 is decided as before.
    /// The chances are the history's (pulled to a prior when it has few runs); the costs its means per attempt, else the
    /// nominal cost of the worker's rank. Without an escalation rung, escalating is worth nothing.
    /// </summary>
    private RepairValue? ExpectedValue(Capataz.Core.Stats.RepairHistory history, string worker, string trigger, string? repo = null)
    {
        var repair = Current.Repair;
        var v = repair.HandCostUsd;
        if (v <= 0 || history.Arms.Count == 0)
            return null;

        var p1 = history.Probability(worker, trigger, repo);
        var c1 = history.MeanCost(worker) is > 0 and var own ? own : NominalCost(worker);
        double p2 = 0, c2 = 0, escalate = 0;
        if (repair.Rung2Attempts > 0 && repair.MaxClaudeCalls > 0)
        {
            p2 = history.Probability(ClaudeName, trigger, repo);
            c2 = history.MeanCost(ClaudeName) is > 0 and var claude ? claude : NominalCost(ClaudeName);
            escalate = p2 * v - c2;
        }
        var delay = Math.Max(0, repair.DelayCostUsd);
        // A failed cheap attempt still leaves the escalation, only later.
        var tryRung1 = p1 * v - c1 + (1 - p1) * (escalate - delay);
        return new RepairValue(worker, v, Round(p1), Round(c1), Round(p2), Round(c2), delay, Round(tryRung1), Round(escalate),
            escalate > tryRung1);
    }

    private static double Round(double value) => Math.Round(value, 4);

    private static PolicyChoice Go(PolicyRequest request, string worker, string? model, string? effort, string reason) =>
        new(true, Resolution(request, worker, model, effort, reason));

    private static PolicyChoice Stop(PolicyRequest request, string? why, RepairValue? value = null) =>
        new(false, Resolution(request, request.PlannedWorker, request.PlannedModel, request.PlannedEffort, request.PlannedReason), why, value);

    private static RouteResolution Resolution(
        PolicyRequest request, string worker, string? model, string? effort, string reason) =>
        new(request.Role.ToString().ToLowerInvariant(), request.PlannedWorker, request.PlannedModel, request.PlannedEffort,
            worker, model, effort, reason);

    private static bool Is(string? value, string? other) => string.Equals(value, other, StringComparison.OrdinalIgnoreCase);
}
