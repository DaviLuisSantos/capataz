using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Routing;

/// <summary>
/// One decision over (provider, model, effort) for an action, by the phases A–D of the spec (section 4): hard gates,
/// expansion of the matrix, continuous shadow price of each provider's quota, and the final score
/// <c>Q̂ − λ·Ĉ + cache − latency</c>. It ranks and explains; it reserves nothing and changes no state.
/// </summary>
public sealed class UnifiedRouteSelector(
    IWorkerCatalog catalog,
    IOptions<CapatazOptions> options,
    IRouteSignals signals,
    IQuotaReservations reservations,
    IWorkerHealth health,
    TimeProvider time,
    IBudgetGuard budget) : IRouteSelector
{
    private static readonly string[] EffortOrder = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    /// <summary>Failure reasons that tell an open circuit is about quota (so the caller can wait for the reset).</summary>
    private static readonly string[] QuotaMarkers = ["quota", "rate limit", "rate_limit", "ratelimit", "429", "usage limit"];

    /// <summary>Quality prior of an ordinary candidate, before the tier of its model and effort and its history.</summary>
    private const double BasePrior = 0.6;
    private const double AdvancedModelPrior = 0.08;
    private const double AdvancedModelCost = 1.6;

    /// <summary>A repair on its first attempt that keeps the family and raises the effort.</summary>
    private const double EscalationBonus = 0.3;

    /// <summary>A repair on its first attempt that repeats the family at the same (or a lower) effort.</summary>
    private const double RepeatPenalty = 0.15;

    /// <summary>A repair from its second attempt in the family that already failed (or wrote the code).</summary>
    private const double FailedFamilyPenalty = 0.5;

    public async Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct)
    {
        var o = options.Value;
        var router = o.Router;
        var md = router.Multidimensional;
        var policy = ActionRoutingPolicies.For(request.Action, md);
        var now = (time ?? TimeProvider.System).GetUtcNow();

        // Phase A: hard eligibility gates.
        var eligibility = await catalog.EligibleAsync(request.Candidates, request.ForceClaude, ct, request.PromptTokens)
            .ConfigureAwait(false);
        var excluded = eligibility.Excluded.ToList();
        var hardOut = new HashSet<string>(
            excluded.Where(e => WorkerExclusions.CannotRun(e.Reason)
                                || e.Reason is WorkerExclusions.ContextTooSmall or WorkerExclusions.CircuitOpen
                                    or WorkerExclusions.QuotaExhausted)
                .Select(e => e.Name),
            StringComparer.OrdinalIgnoreCase);
        var userOut = new HashSet<string>(request.ExcludedProviders ?? [], StringComparer.OrdinalIgnoreCase);

        var entries = new List<WorkerEntry>();
        foreach (var entry in eligibility.Eligible.DistinctBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (hardOut.Contains(entry.Name) || userOut.Contains(entry.Name))
                continue;
            // An open circuit never comes back, not even when nothing else is left.
            if (health is not null && !health.IsAvailable(entry.Name))
            {
                hardOut.Add(entry.Name);
                if (!excluded.Any(e => string.Equals(e.Name, entry.Name, StringComparison.OrdinalIgnoreCase)
                                       && e.Reason == WorkerExclusions.CircuitOpen))
                    excluded.Add(new WorkerExclusion(entry.Name, WorkerExclusions.CircuitOpen));
                continue;
            }
            entries.Add(entry);
        }

        var routeSignals = await ReadSignalsAsync(request.RepoPath, ct).ConfigureAwait(false);

        if (entries.Count == 0)
            return Blocked(request, excluded, routeSignals, softBlocked: []);

        var monthSpentUsd = entries.Any(e => e.Billing == WorkerBilling.Money)
            ? await ReadMonthMoneySpentAsync(now, ct).ConfigureAwait(false)
            : 0m;

        // Phase C: shadow price of each provider.
        var pressures = entries.ToDictionary(e => e.Name, e => Pressure(e, routeSignals, o, monthSpentUsd), StringComparer.OrdinalIgnoreCase);

        // An exhausted free pool is out before scoring whenever anything else can run.
        var freeExhausted = entries.Where(e => e.Billing == WorkerBilling.Free
            && pressures[e.Name].SoftBlockedForUnprotected).ToList();
        if (freeExhausted.Count > 0 && freeExhausted.Count < entries.Count)
        {
            foreach (var e in freeExhausted)
                excluded.Add(new WorkerExclusion(e.Name, WorkerExclusions.QuotaExhausted));
            entries = entries.Except(freeExhausted).ToList();
        }

        // Unprotected actions leave the last points of a pressed subscription to the protected ones.
        var softBlocked = new List<WorkerEntry>();
        if (!policy.ProtectedUnderQuotaPressure && !request.ForceClaude)
        {
            softBlocked = entries.Where(e => pressures[e.Name].SoftBlockedForUnprotected).ToList();
            foreach (var e in softBlocked)
                excluded.Add(new WorkerExclusion(e.Name, WorkerExclusions.Quota));
            entries = entries.Except(softBlocked).ToList();
        }
        if (entries.Count == 0)
            return Blocked(request, excluded, routeSignals, softBlocked);

        // Phase B: the (provider, model, effort) matrix.
        var candidates = new List<(RouteCandidate Candidate, int ModelIndex)>();
        foreach (var entry in entries)
        {
            var unavailable = new List<string>();
            var before = candidates.Count;
            foreach (var (model, index) in Models(entry, request, policy))
            {
                if (health is not null && model is not null && !health.IsAvailable(entry.Name, model))
                {
                    unavailable.Add(model);
                    continue;
                }
                var family = ModelFamilies.Of(entry, model);
                foreach (var effort in Efforts(entry, request, policy))
                    candidates.Add((new RouteCandidate(entry.Name, model, effort, entry, family), index));
            }
            // Every model of the worker is resting: it leaves the choice as an open circuit, so the record says why.
            if (candidates.Count == before && unavailable.Count > 0)
                excluded.Add(new WorkerExclusion(entry.Name, WorkerExclusions.CircuitOpen));
        }
        if (candidates.Count == 0)
            return Blocked(request, excluded, routeSignals, softBlocked);

        // A review is better from a family other than the author's, when there is one.
        if ((request.Action == RouteAction.Review || policy.RequireDistinctFamilyFromAuthor)
            && !string.IsNullOrWhiteSpace(request.AuthorModelFamily))
        {
            var distinct = candidates.Where(c => !SameFamily(c.Candidate.ModelFamily, request.AuthorModelFamily)).ToList();
            if (distinct.Count > 0)
                candidates = distinct;
        }

        // Phase D: cost, quality, cache, latency and the final score.
        var previousFamily = PreviousFamily(request);
        var dshPeak = (double)PriceCalculator.PeakMultiplier(o.Lead.DshPrice, now);
        // The plan a worker needs is made by the lead, so it is priced by the lead's quota or money, not the worker's.
        var leadPlanCost = LeadPlanCost(o, pressures, routeSignals);
        var scored = new List<(RouteScoreBreakdown Score, int ModelIndex, bool Idle)>();
        foreach (var (candidate, modelIndex) in candidates)
        {
            var entry = candidate.Entry;
            var pressure = pressures[entry.Name];

            var peak = string.Equals(entry.Name, "dsh", StringComparison.OrdinalIgnoreCase) ? dshPeak : 1.0;
            // A free model costs nothing, and a list of free models is in order of preference, not a cheap and an
            // advanced tier: every free model weighs as the first one, so the order of the list breaks the tie.
            var free = IsFreeModel(candidate.Model);
            var tier = free ? 0 : modelIndex;
            var modelWeight = free ? 1.0 : ModelCostWeight(entry.Name, candidate.Model, tier, md);
            var baseCost = free ? 0.0 : entry.CostRank / 100.0 * peak * modelWeight;
            var effortMultiplier = ShadowPriceCalculator.EffortMultiplier(candidate.Effort, md);
            var effectiveCost = baseCost * effortMultiplier;
            var planPenalty = entry.NeedsPlan && !request.PlanSkipSignals && request.Action is RouteAction.Direct or RouteAction.Subtask
                ? leadPlanCost
                : 0.0;

            var history = History(entry, request, routeSignals, router);
            var quality = Quality(candidate, tier, history, o.Router.Bandit.PriorKappa, md)
                          + RepairAdjustment(request, policy, candidate, previousFamily);

            var cacheHit = Same(candidate.Provider, request.PreviousProvider)
                           && Same(candidate.Model, request.PreviousModel)
                           && Same(candidate.Effort, request.PreviousEffort)
                           && !pressure.SoftBlockedForUnprotected
                           && pressure.PacedPercent < router.EffectiveWarnAtPercent;
            double cacheBonus = 0.0;
            if (cacheHit)
            {
                if (request.PromptTokens is > 0)
                {
                    var cacheScale = Math.Clamp((double)request.PromptTokens.Value / Math.Max(1, md.CacheBonusFullTokens), 0.25, 2.0);
                    cacheBonus = policy.CacheAffinityBonus * cacheScale;
                }
                else
                {
                    cacheBonus = policy.CacheAffinityBonus;
                }
            }
            var latency = history is { MedianDurationMs: > 0 } h ? policy.LatencyWeight * (h.MedianDurationMs / 60000.0) : 0.0;

            var total = quality - pressure.ShadowPrice * effectiveCost - planPenalty + cacheBonus - latency;
            scored.Add((new RouteScoreBreakdown(candidate, quality, baseCost, effortMultiplier, effectiveCost,
                pressure.ShadowPrice, cacheBonus, latency, total, 0, planPenalty), modelIndex,
                entry.Billing == WorkerBilling.Subscription && pressure.UnderPace));
        }

        // Below the quality floor only when nothing reaches it.
        var floor = Math.Max(policy.MinQualityFloor, ComplexityFloor(request.Complexity, md));
        if (floor > 0 && scored.Any(s => s.Score.QualityEstimate >= floor))
            scored = scored.Where(s => s.Score.QualityEstimate >= floor).ToList();

        var ordered = scored
            .OrderByDescending(s => s.Score.TotalScore + (IsFreeFirstEligible(s.Score, request, floor) ? 0.05 : 0.0))
            .ThenBy(s => s.Score.ShadowPrice)
            .ThenBy(s => s.Idle ? 0 : 1)
            .ThenBy(s => s.Score.Candidate.Provider, StringComparer.Ordinal)
            .ThenBy(s => s.ModelIndex)
            .ThenBy(s => EffortRank(s.Score.Candidate.Effort))
            .Select(s => s.Score)
            .ToList();
        var propensities = ShadowPriceCalculator.Softmax(ordered.Select(s => s.TotalScore).ToList());
        var ranked = ordered.Select((s, i) => s with { Propensity = propensities[i] }).ToList();

        var best = ranked[0];
        var c = best.Candidate;
        var reason = $"{request.Action}: {c.Provider}/{c.Model ?? "default"}/{c.Effort ?? "default"} "
                     + $"score {best.TotalScore:0.###} (Q {best.QualityEstimate:0.###}, λ {best.ShadowPrice:0.###}, "
                     + $"C {best.EffectiveCost:0.###}, cache {best.CacheBonus:0.###}, latency {best.LatencyPenalty:0.###})";
        return new RouteSelectionResult(true, c, reason, ranked, excluded);
    }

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

    private RouteSelectionResult Blocked(RouteSelectionRequest request, List<WorkerExclusion> excluded,
        RouteSignals routeSignals, IReadOnlyList<WorkerEntry> softBlocked)
    {
        var quotaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in excluded)
        {
            if (WorkerExclusions.IsQuota(e.Reason) || e.Reason == WorkerExclusions.Budget)
                quotaNames.Add(e.Name);
            else if (e.Reason == WorkerExclusions.CircuitOpen && health?.GetStatus(e.Name) is { } s
                     && s.LastFailureReason is { } r && QuotaMarkers.Any(m => r.Contains(m, StringComparison.OrdinalIgnoreCase)))
                quotaNames.Add(e.Name);
        }
        foreach (var e in softBlocked)
            quotaNames.Add(e.Name);

        if (quotaNames.Count == 0)
            return new RouteSelectionResult(false, null, $"{request.Action}: no worker can run", [], excluded,
                RouteBlockReasons.NoAvailableWorker);

        DateTimeOffset? resetsAt = null;
        foreach (var name in quotaNames)
        {
            var source = catalog.Get(name).QuotaSource;
            var times = routeSignals.Quotas
                .Where(q => Same(q.Worker, name) || (source is not null && Same(q.Worker, source)))
                .Select(q => q.ResetsAt)
                .Append(health?.GetStatus(name).CircuitOpenUntil);
            foreach (var t in times)
            {
                if (t is { } v && (resetsAt is null || v < resetsAt))
                    resetsAt = v;
            }
        }
        var until = resetsAt is { } at ? $" until {at:O}" : "";
        return new RouteSelectionResult(false, null,
            $"{request.Action}: quota exhausted ({string.Join(", ", quotaNames.Order(StringComparer.Ordinal))}){until}",
            [], excluded, RouteBlockReasons.QuotaExhausted);
    }

    /// <summary>The shadow price of the provider: its quota window, its money budget or, without a reading, the base price.</summary>
    /// <summary>
    /// What the plan costs in score points: the lead's own cost (its cost rank) at the lead's shadow price, read for the
    /// lead even when it is not an enabled worker; the fixed legacy penalty at the base price when the lead is unknown.
    /// </summary>
    private double LeadPlanCost(CapatazOptions o, IReadOnlyDictionary<string, QuotaPressureSnapshot> pressures, RouteSignals routeSignals)
    {
        var name = string.IsNullOrWhiteSpace(o.Lead.Provider) ? "claude" : o.Lead.Provider.Trim();
        try
        {
            var lead = WorkerDefaults.Resolve(name, o);
            var price = pressures.TryGetValue(lead.Name, out var known) ? known.ShadowPrice : Pressure(lead, routeSignals, o).ShadowPrice;
            if (lead.Billing == WorkerBilling.Free && price == 0)
                return 0.0;
            return price * lead.CostRank / 100.0;
        }
        catch (Exception)
        {
            return o.Router.Multidimensional.BaseShadowPrice * ProviderRanking.LeadPlanPenalty / 100.0;
        }
    }

    private async Task<decimal> ReadMonthMoneySpentAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (budget is null)
            return 0m;
        try
        {
            return await budget.MoneySpentAsync(new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero), now, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return 0m;
        }
    }

    private QuotaPressureSnapshot Pressure(WorkerEntry entry, RouteSignals routeSignals, CapatazOptions o, decimal monthSpentUsd = 0m)
    {
        var router = o.Router;
        if (entry.Billing == WorkerBilling.Money)
        {
            var outstanding = reservations?.Outstanding(QuotaScopes.Money) ?? 0m;
            return ShadowPriceCalculator.ForMoney(entry.Name, monthSpentUsd, outstanding, o.Budget.MonthlyMoneyUsd,
                router.Bandit.LambdaPerUsd, router);
        }

        var own = routeSignals.Quotas.Where(q => Same(q.Worker, entry.Name)).ToList();
        if (own.Count == 0 && entry.QuotaSource is { } src)
            own = routeSignals.Quotas.Where(q => Same(q.Worker, src)).ToList();
        if (entry.Billing == WorkerBilling.Free)
        {
            if (own.Count == 0)
                return ShadowPriceCalculator.ForFreeTier(entry.Name, 0, false, null, router);
            var freeWindow = own.OrderByDescending(q => q.PacedPercent).ThenByDescending(q => q.UsedPercent).First();
            return ShadowPriceCalculator.ForFreeTier(entry.Name, freeWindow.UsedPercent,
                freeWindow.UsedPercent >= 100.0, freeWindow.ResetsAt, router);
        }
        if (own.Count == 0)
            return ShadowPriceCalculator.Unknown(entry.Name, entry.Billing, router);

        // The most restrictive reading; the quota is idle only when every window is.
        var window = own.OrderByDescending(q => q.PacedPercent).ThenByDescending(q => q.UsedPercent).First();
        var underPace = own.All(q => q.UnderPace);

        // The signal already counts what the runs in flight hold unless it says otherwise (HeldPoints null).
        var held = 0.0;
        if (window.HeldPoints is null && reservations is not null && entry.QuotaSource is { } source)
        {
            var quota = QuotaScopes.HeldQuota(reservations, o, source);
            held = IsWeekly(window.Window) ? quota.SevenDayPoints : quota.FiveHourPoints;
        }

        var elapsed = window.Elapsed ?? 0; // null: the window's reset or length is unknown
        var used = window.UsedPercent + held;
        var paced = window.PacedPercent + held;
        if (held > 0)
            underPace = underPace && elapsed > 0 && used < 100 * elapsed - QuotaPace.IdleMargin;
        return ShadowPriceCalculator.ForSubscription(entry.Name, used, paced, elapsed, underPace, window.ResetsAt, router);
    }

    private static bool IsWeekly(string window) =>
        window.Contains("week", StringComparison.OrdinalIgnoreCase)
        || window.Contains("7d", StringComparison.OrdinalIgnoreCase)
        || window.Contains("seven", StringComparison.OrdinalIgnoreCase)
        || window.Contains("semana", StringComparison.OrdinalIgnoreCase);

    /// <summary>Models of the worker to weigh, with their index (0 = primary): null when it lists none.</summary>
    private static IEnumerable<(string? Model, int Index)> Models(WorkerEntry entry, RouteSelectionRequest request, ActionRoutingPolicy policy)
    {
        // The model the request named is the only one, even when the worker does not list it.
        if (request.Pin is { Model: { } pinned } pin && Same(pin.Provider, entry.Name))
            return [(pinned, Math.Max(0, entry.Models.ToList().FindIndex(m => Same(m, pinned))))];
        if (entry.Models.Count == 0)
            return [(null, 0)];
        // Haiku only competes when the whole list is weighed: first in it, it would push opus out of the first two.
        var withHaiku = policy.WeighAllModels
                        || Same(entry.Name, AnthropicOptions.ProviderName)
                        || request.Action is RouteAction.Triage or RouteAction.Scout or RouteAction.Answer
                        || Same(request.Complexity, Complexities.Trivial)
                        || Same(request.Complexity, Complexities.Simple);
        var all = withHaiku
                  || request.Action == RouteAction.Review
                  || (request.Action is RouteAction.Plan or RouteAction.Repair && request.Attempt >= 2);
        var models = withHaiku
            ? entry.Models
            : entry.Models.Where(m => !string.Equals(m, "haiku", StringComparison.OrdinalIgnoreCase)).ToList();
        return models.Select((m, i) => ((string?)m, i)).Take(all ? models.Count : 2);
    }

    /// <summary>Efforts of the worker to weigh: null when it lists none; never above the policy's maximum.</summary>
    private static IReadOnlyList<string?> Efforts(WorkerEntry entry, RouteSelectionRequest request, ActionRoutingPolicy policy)
    {
        if (entry.Efforts.Count == 0)
            return [null];
        if (request.Pin?.Effort is { } pinned && entry.Efforts.FirstOrDefault(e => Same(e, pinned)) is { } named)
            return [named];
        var max = policy.MaxEffort is { } m ? EffortRank(m) : int.MaxValue;
        var allowed = entry.Efforts.Where(e => EffortRank(e) <= max).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (allowed.Count == 0)
            return [null];

        if (policy.WeighAllEfforts
            && request.Action is RouteAction.Direct or RouteAction.Subtask or RouteAction.Answer)
            return allowed.Cast<string?>().ToList();

        IEnumerable<string> wanted = request.Action switch
        {
            RouteAction.Direct or RouteAction.Subtask => [policy.DefaultEffort, "low"],
            RouteAction.Plan or RouteAction.Repair when request.Attempt >= 2 => ["medium", "high"],
            RouteAction.Repair when policy.EscalateEffortBeforeFamily => allowed
                .Where(e => EffortRank(e) > EffortRank(request.PreviousEffort ?? policy.DefaultEffort))
                .Append(policy.DefaultEffort),
            _ => [policy.DefaultEffort]
        };
        var picked = allowed.Where(e => wanted.Contains(e, StringComparer.OrdinalIgnoreCase)).ToList();
        return picked.Count > 0 ? picked.Cast<string?>().ToList() : allowed.Cast<string?>().ToList();
    }

    /// <summary>Free-First tie-break: a healthy free candidate meeting the floor, on a non-complex task.</summary>
    private static bool IsFreeFirstEligible(RouteScoreBreakdown score, RouteSelectionRequest request, double floor) =>
        score.Candidate.Entry.Billing == WorkerBilling.Free
        && score.ShadowPrice < 1e9 // pressure below the exhausted level is checked via SoftBlocked upstream
        && request.Action is RouteAction.Triage or RouteAction.Scout or RouteAction.Answer
            or RouteAction.Direct or RouteAction.Subtask
        && !string.Equals(request.Complexity, "complex", StringComparison.OrdinalIgnoreCase)
        && score.QualityEstimate >= floor;

    private static int EffortRank(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort)) return 3;
        var i = Array.FindIndex(EffortOrder, e => string.Equals(e, effort.Trim(), StringComparison.OrdinalIgnoreCase));
        return i < 0 ? 3 : i;
    }

    /// <summary>Past runs of the worker for this kind of work: in this repository first, else in all of them.</summary>
    private static HistorySignal? History(WorkerEntry entry, RouteSelectionRequest request, RouteSignals routeSignals, RouterOptions router)
    {
        var question = request.Action is RouteAction.Answer or RouteAction.Triage or RouteAction.Scout;
        var own = routeSignals.History
            .Where(h => Same(h.Worker, entry.Name) && h.Question == question && h.Runs >= Math.Max(1, router.HistoryMinRuns))
            .ToList();
        return own.FirstOrDefault(h => h.ThisRepo) ?? own.FirstOrDefault(h => !h.ThisRepo);
    }

    /// <summary>Prior by the tier of model and effort, moved toward the observed success rate by the weight of the runs.</summary>
    /// <summary>
    /// A free model: an OpenRouter <c>:free</c> / <c>openrouter/free</c> variant, an OpenCode <c>-free</c> variant,
    /// or <c>opencode/big-pickle</c>, with or without a provider prefix.
    /// </summary>
    public static bool IsFreeModel(string? model) =>
        model?.Trim() is { Length: > 0 } m
        && (m.EndsWith(":free", StringComparison.OrdinalIgnoreCase)
            || m.EndsWith("-free", StringComparison.OrdinalIgnoreCase)
            || m.EndsWith("openrouter/free", StringComparison.OrdinalIgnoreCase)
            || string.Equals(m, "opencode/big-pickle", StringComparison.OrdinalIgnoreCase));

    private static double Quality(RouteCandidate candidate, int modelIndex, HistorySignal? history, double kappa,
        MultidimensionalRoutingOptions md)
    {
        var tierPrior = QualityPrior(candidate.Provider, candidate.Model, md)
                        ?? BasePrior + (modelIndex > 0 ? AdvancedModelPrior : 0);
        var prior = tierPrior + EffortPrior(candidate.Effort);
        if (history is not { Runs: > 0 } h)
            return prior;
        var rate = (double)h.Succeeded / h.Runs;
        if (h.WilsonHigh >= h.WilsonLow)
            rate = Math.Clamp(rate, h.WilsonLow, h.WilsonHigh);
        var weight = h.Runs / (h.Runs + Math.Max(1, kappa));
        return prior + weight * (rate - tierPrior);
    }

    /// <summary>The configured prior of the worker for this model (longest matching part, else <c>*</c>); null without one.</summary>
    public static double? QualityPrior(string provider, string? model, MultidimensionalRoutingOptions md)
    {
        if (!md.QualityPriors.TryGetValue(provider, out var byModel) || byModel.Count == 0)
            return null;
        if (model is { Length: > 0 })
        {
            var match = byModel
                .Where(p => p.Key != "*" && model.Contains(p.Key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Key.Length)
                .Select(p => (double?)p.Value)
                .FirstOrDefault();
            if (match is not null)
                return match;
        }
        return byModel.TryGetValue("*", out var any) ? any : null;
    }

    private static double ModelCostWeight(string provider, string? model, int modelIndex, MultidimensionalRoutingOptions md)
    {
        if (md.ModelCostWeights.TryGetValue(provider, out var byModel) && byModel.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(model))
            {
                var match = byModel
                    .Where(p => p.Key != "*" && p.Key.Length > 0 && model.Contains(p.Key, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => p.Key.Length)
                    .Select(p => (double?)p.Value)
                    .FirstOrDefault();
                if (match is not null)
                    return match.Value;
            }
            if (byModel.TryGetValue("*", out var any))
                return any;
        }
        return modelIndex == 0 ? 1.0 : AdvancedModelCost;
    }

    private static double ComplexityFloor(string? complexity, MultidimensionalRoutingOptions md)
    {
        if (string.IsNullOrWhiteSpace(complexity))
            return 0.0;
        return md.ComplexityQualityFloors.TryGetValue(complexity.Trim(), out var v) ? v : 0.0;
    }

    private static double EffortPrior(string? effort) => effort?.Trim().ToLowerInvariant() switch
    {
        null or "" => 0.01,
        "none" or "minimal" => -0.04,
        "low" => 0,
        "medium" => 0.03,
        "high" => 0.05,
        "xhigh" or "max" => 0.06,
        _ => 0
    };

    /// <summary>The family that last failed (or the author's); null when unknown.</summary>
    private string? PreviousFamily(RouteSelectionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.PreviousProvider))
            return ModelFamilies.Of(catalog.Get(request.PreviousProvider), request.PreviousModel);
        if (!string.IsNullOrWhiteSpace(request.PreviousModel))
            return ModelFamilies.FromModel(request.PreviousModel);
        return string.IsNullOrWhiteSpace(request.AuthorModelFamily) ? null : request.AuthorModelFamily;
    }

    /// <summary>
    /// A repair first raises the effort of the same family; from the second attempt it leaves the family that failed
    /// (and the author's).
    /// </summary>
    private static double RepairAdjustment(RouteSelectionRequest request, ActionRoutingPolicy policy, RouteCandidate candidate,
        string? previousFamily)
    {
        if (request.Action != RouteAction.Repair)
            return 0;
        if (request.Attempt <= 1)
        {
            if (!policy.EscalateEffortBeforeFamily || previousFamily is null || !SameFamily(candidate.ModelFamily, previousFamily))
                return 0;
            var previous = request.PreviousEffort ?? policy.DefaultEffort;
            return candidate.Effort is not null && EffortRank(candidate.Effort) > EffortRank(previous)
                ? EscalationBonus
                : -RepeatPenalty;
        }

        var failed = SameFamily(candidate.ModelFamily, previousFamily)
                     || SameFamily(candidate.ModelFamily, request.AuthorModelFamily);
        return failed ? -FailedFamilyPenalty : 0;
    }

    private static bool SameFamily(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
}
