using Capataz.Core.Routing;

namespace Capataz.Core;

/// <summary>Settings of the unified route selector (<c>Capataz:Router:Multidimensional</c>).</summary>
public sealed class MultidimensionalRoutingOptions
{
    /// <summary>"legacy", "shadow" (default: records divergences, changes nothing) or "active".</summary>
    public string Mode { get; set; } = RoutingModes.Shadow;
    /// <summary>Names of <see cref="RouteAction"/>; empty with Mode=active means all actions.</summary>
    public List<string> ActiveActions { get; set; } = [];
    public double CriticalReservePercent { get; set; } = 92;
    public double IdleShadowPrice { get; set; } = 0.08;
    public double BaseShadowPrice { get; set; } = 0.35;
    public double ShadowSteepness { get; set; } = 2.2;
    public double CacheAffinityBonus { get; set; } = 0.08;
    /// <summary>Conservative reservation (5-hour window) when the quota weights are not fitted.</summary>
    public double DefaultFiveHourPoints { get; set; } = 2.0;
    public double DefaultSevenDayPoints { get; set; } = 0.3;
    public Dictionary<string, double> EffortMultipliers { get; set; } = new(StringComparer.OrdinalIgnoreCase)
        { ["none"] = 0.8, ["minimal"] = 0.8, ["low"] = 1.0, ["medium"] = 1.5, ["high"] = 2.4, ["xhigh"] = 3.5, ["max"] = 3.5 };
    /// <summary>Multiplier when the effort is not set (the worker's implicit level).</summary>
    public double ImplicitEffortMultiplier { get; set; } = 1.15;

    /// <summary>
    /// Quality prior (0–1) of a worker, by a part of the model name: <c>QualityPriors:claude:opus = 0.88</c>, with
    /// <c>*</c> for the worker's other models. The longest part found in the model wins. A worker or model without one
    /// keeps the built-in prior (0.6, +0.08 for a non-free second model). History still moves it toward what was seen.
    /// </summary>
    public Dictionary<string, Dictionary<string, double>> QualityPriors { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = new() { ["*"] = 0.80, ["haiku"] = 0.66, ["sonnet"] = 0.80, ["opus"] = 0.88 },
        ["anthropic"] = new(StringComparer.OrdinalIgnoreCase) { ["*"] = 0.80, ["haiku"] = 0.66, ["sonnet"] = 0.80, ["opus"] = 0.88 },
        ["codex"] = new() { ["*"] = 0.80, ["luna"] = 0.76, ["terra"] = 0.82 },
        ["gemini"] = new() { ["*"] = 0.76, ["hydrogen"] = 0.80, ["carbon"] = 0.72 },
        ["dsh"] = new() { ["*"] = 0.68, ["flash"] = 0.64, ["v4-pro"] = 0.74 },
        ["agy-claude"] = new() { ["*"] = 0.76 },
        ["agy-gemini"] = new() { ["*"] = 0.72 },
        ["copilot"] = new() { ["*"] = 0.70 },
        ["opencode"] = new() { ["*"] = 0.50, ["nemotron"] = 0.56, ["gemma"] = 0.52, ["openrouter/free"] = 0.48 },
    };
    public int CacheBonusFullTokens { get; set; } = 30_000;

    public Dictionary<string, Dictionary<string, double>> ModelCostWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = new(StringComparer.OrdinalIgnoreCase) { ["haiku"] = 0.25, ["sonnet"] = 1.0, ["opus"] = 2.5 },
        ["anthropic"] = new(StringComparer.OrdinalIgnoreCase) { ["haiku"] = 0.05, ["sonnet"] = 1.0, ["opus"] = 2.0 },
        ["dsh"] = new(StringComparer.OrdinalIgnoreCase) { ["flash"] = 0.4, ["pro"] = 1.0 },
        ["gemini"] = new(StringComparer.OrdinalIgnoreCase) { ["hydrogen"] = 0.4, ["carbon"] = 1.0 },
        ["codex"] = new(StringComparer.OrdinalIgnoreCase) { ["luna"] = 0.7, ["terra"] = 1.0 }
    };

    public Dictionary<string, double> ComplexityQualityFloors { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [Complexities.Trivial] = 0.65,
        [Complexities.Simple] = 0.72,
        [Complexities.Moderate] = 0.78,
        [Complexities.Complex] = 0.86
    };
    public Dictionary<string, ActionPolicyOptions> Actions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsActiveFor(RouteAction a) =>
        string.Equals(Mode, RoutingModes.Active, StringComparison.OrdinalIgnoreCase)
        && (ActiveActions.Count == 0 || ActiveActions.Any(n => string.Equals(n, a.ToString(), StringComparison.OrdinalIgnoreCase)));
}

public sealed class ActionPolicyOptions
{
    public string? DefaultEffort { get; set; }
    public string? MaxEffort { get; set; }
    public double? MinQualityFloor { get; set; }
    public bool? Protected { get; set; }
    public bool? RequireDistinctFamily { get; set; }
    public bool? EscalateEffortBeforeFamily { get; set; }
    public double? LatencyWeight { get; set; }
    public bool? WeighAllEfforts { get; set; }
    public bool? WeighAllModels { get; set; }
}

public sealed class ContextRoutingOptions
{
    public bool Enabled { get; set; } = true;
    public double CharsPerToken { get; set; } = 3.5;
    public double SafetyFactor { get; set; } = 1.25;
    public int ReserveTokens { get; set; } = 24000;
    public int PromptOverheadChars { get; set; } = 4000;
}

public sealed class RouterOptions
{
    /// <summary>Multidimensional routing (provider, model, effort, action, quota): legacy, shadow or active.</summary>
    public MultidimensionalRoutingOptions Multidimensional { get; set; } = new();

    /// <summary>
    /// Automatically pick fast, balanced or strong model tiers per task and complexity across multi-model providers.
    /// Anthropic has its own switch, <see cref="AnthropicOptions.AutoSelectModel"/>.
    /// </summary>
    public bool AutoSelectModel { get; set; } = true;

    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Ordered providers the router tries ("claude", "gemini", "openrouter", "ollama", "codex" or "dsh"); the first that
    /// answers wins. Empty = the legacy <see cref="Provider"/> and <see cref="Fallback"/> pair.
    /// </summary>
    public List<string> Providers { get; set; } = [];

    /// <summary><see cref="Providers"/>, or the legacy <see cref="Provider"/> followed by <see cref="Fallback"/>; no blanks or repeats.</summary>
    public IReadOnlyList<string> EffectiveProviders
    {
        get
        {
            IEnumerable<string?> source = Providers.Count > 0 ? Providers : new[] { Provider, Fallback };
            return source
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!.Trim().ToLowerInvariant())
                .Distinct()
                .ToList();
        }
    }

    /// <summary>Legacy: "claude" (default), "ollama" or "gemini". Prefer <see cref="Providers"/>.</summary>
    public string Provider { get; set; } = "claude";
    public string Executable { get; set; } = "claude";
    public string Model { get; set; } = "haiku";

    /// <summary>
    /// The worker comes from the rule advisor (cheapest eligible, quota, history, thread affinity); the router model only
    /// classifies the request (question, plan, confidence, model and effort of that worker). false = the model also
    /// picks the worker.
    /// </summary>
    public bool WorkerByRules { get; set; } = true;

    /// <summary>
    /// Changes routed to a worker in <see cref="PlanForWorkers"/> always get a plan from the lead (small jobs stay one
    /// subtask). false = the router's own choice.
    /// </summary>
    public bool PlanForCheapWorkers { get; set; } = true;

    /// <summary>The cheap workers for <see cref="PlanForCheapWorkers"/>. Configured values are added to the default.</summary>
    public List<string> PlanForWorkers { get; set; } = ["dsh"];

    /// <summary>
    /// Workers kept for complex tasks: never the automatic first choice, and a fallback, escalation lead or repair only
    /// when the router called the task complex. A worker named by the request still runs. Empty = no reservation.
    /// </summary>
    public List<string> ComplexOnly { get; set; } = [];

    /// <summary>
    /// Share (0 to 1) of the changes <see cref="PlanForCheapWorkers"/> would send to the lead that run directly
    /// instead, drawn at random and recorded in the decision (<c>planTrial</c>), to measure whether the lead pays on
    /// small jobs. A direct job that fails still gets its planned retry. 0 = no trial.
    /// </summary>
    public double PlanTrialRate { get; set; } = 0.5;
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>A worker with this much of its quota used is not a candidate.</summary>
    public double AvoidAtPercent { get; set; } = 90;

    /// <summary>From this much of its quota used, the router is told to prefer another worker.</summary>
    public double WarnAtPercent { get; set; } = 75;

    /// <summary>
    /// Judge each quota window by its pace: the warn and avoid levels rise with the share of the window already gone,
    /// up to <see cref="PaceCeilingPercent"/> at the reset. false = the fixed levels.
    /// </summary>
    public bool QuotaPacing { get; set; } = true;

    /// <summary>The usage at which a worker is left out right before its window resets.</summary>
    public double PaceCeilingPercent { get; set; } = 95;

    /// <summary>
    /// Real remaining quota (100 − used, not paced) under which a worker is left out whatever the pace credit says: a
    /// window at 92% with two days to go has to last two days, and a run would die half-way when it runs out. 0 = off.
    /// </summary>
    public double MinRemainingPercent { get; set; } = 10;

    /// <summary>
    /// The rule advisor puts a subscription worker whose quota is going unused (well under the pace of every one of its
    /// windows) ahead of the pay-per-use workers.
    /// </summary>
    public bool PreferIdleSubscription { get; set; } = true;

    /// <summary>
    /// The order in which workers are preferred, per kind of task ("simple" and "default"). Workers listed come first, in
    /// that order; the others follow by cost. A configured list replaces the default one; an empty list = the automatic ranking.
    /// </summary>
    public Dictionary<string, List<string>> Order { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["simple"] = ["opencode", "gemini", "codex", "dsh", "copilot", "agy-gemini", "agy-claude", "claude"],
        ["default"] = ["gemini", "codex", "dsh", "copilot", "agy-gemini", "agy-claude", "opencode", "claude"],
    };

    /// <summary>The explicit order for a task: "simple" when <paramref name="simple"/> is true, "default" otherwise; null when none is set.</summary>
    public IReadOnlyList<string>? OrderFor(bool? simple)
    {
        if (Order is null)
            return null;
        var key = simple == true ? "simple" : "default";
        var found = Order.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        return found.Value is { Count: > 0 } list ? list : null;
    }

    /// <summary>
    /// <see cref="WarnAtPercent"/> when it is below <see cref="AvoidAtPercent"/>; otherwise 15 points below the avoid
    /// level, so there is always a range in which a worker is only discouraged before it is left out.
    /// </summary>
    public double EffectiveWarnAtPercent =>
        WarnAtPercent < AvoidAtPercent ? WarnAtPercent : Math.Max(0, AvoidAtPercent - 15);

    public int HistoryDays { get; set; } = 30;

    /// <summary>Fewer runs than this are not shown to the router.</summary>
    public int HistoryMinRuns { get; set; } = 3;

    /// <summary>off, shadow, hybrid, on or bandit.</summary>
    public string Advisor { get; set; } = "hybrid";

    /// <summary>Age at which a past run weighs half in the arm statistics.</summary>
    public double HalfLifeDays { get; set; } = 21;

    public BanditOptions Bandit { get; set; } = new();

    /// <summary>Legacy: optional fallback provider when the primary router is blocked or fails. Prefer <see cref="Providers"/>.</summary>
    public string? Fallback { get; set; }

    /// <summary>Optional executable override for "codex"/"dsh" in <see cref="Providers"/> after the first (defaults to the provider name on PATH).</summary>
    public string? FallbackExecutable { get; set; }
}

public sealed class BanditOptions
{
    public double PriorKappa { get; set; } = 6;
    public double LambdaPerUsd { get; set; } = 1.5;
    public double MuPerSec { get; set; } = 0.0005;
    public double QuotaPenalty { get; set; } = 0.25;
    public double ExploreFloor { get; set; } = 0.05;
    public int Samples { get; set; } = 1000;
    public string PolicyVersion { get; set; } = "bandit-v1";

    /// <summary>
    /// Paces the cost weight to the money budget: once a day <c>λ ← max(LambdaMinPerUsd, λ + PacingEta · (spent − budget) /
    /// budget)</c>, where budget is <c>Budget.MonthlyMoneyUsd</c> over the days of the month and spent is what the paid
    /// workers cost that day. The paced λ starts at <see cref="LambdaPerUsd"/> and is kept in <c>lambda.json</c> in the
    /// data directory. Without a monthly money limit nothing is paced.
    /// </summary>
    public bool Pacing { get; set; }

    /// <summary>Step of the daily pacing of λ.</summary>
    public double PacingEta { get; set; } = 0.5;

    /// <summary>The floor of the paced λ.</summary>
    public double LambdaMinPerUsd { get; set; } = 0.1;

    /// <summary>
    /// Contextual prior from the nearest past tasks (<see cref="Capataz.Core.Stats.KnnPriorIndex"/>): for each arm, the
    /// <see cref="KnnK"/> past runs of that arm on the same kind of task whose prompt is most similar to this one (cosine
    /// of a local hashed TF-IDF embedding, at least <see cref="KnnMinSimilarity"/>) add their similarity as Beta
    /// pseudo-successes or pseudo-failures to the arm's hierarchical posterior, scaled to at most
    /// <see cref="KnnMaxWeight"/> runs in all. Off by default: <c>capataz stats --advisor</c> compares the bandit with and
    /// without it over the history before it is turned on.
    /// </summary>
    public bool KnnPrior { get; set; }

    public int KnnK { get; set; } = 10;

    /// <summary>Cap on the pseudo-counts of one arm, in runs (the hierarchy's own prior weighs <see cref="PriorKappa"/>).</summary>
    public double KnnMaxWeight { get; set; } = 3;

    public double KnnMinSimilarity { get; set; } = 0.2;

    public Capataz.Core.Stats.KnnSettings KnnSettings() => new(KnnK, KnnMaxWeight, KnnMinSimilarity);
}

/// <summary>The `capataz_ask_advisor` call: a worker asks Claude Opus for advice in one read-only turn.</summary>
public sealed class AdvisorOptions
{
    public bool Enabled { get; set; } = true;
    public string Executable { get; set; } = "claude";
    public string Model { get; set; } = "opus";

    /// <summary>`--max-budget-usd` of one call; null or 0 = no cap.</summary>
    public decimal? MaxBudgetUsd { get; set; } = 0.5m;

    public int MaxTurns { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 300;
}
