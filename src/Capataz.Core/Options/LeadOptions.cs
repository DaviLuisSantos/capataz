namespace Capataz.Core;

public sealed class LeadTier
{
    public string? Model { get; set; }
    public string? Effort { get; set; }
}

public sealed class LeadOptions
{
    public string Executable { get; set; } = "claude";
    public bool Lean { get; set; } = true;
    public string? Model { get; set; } = "sonnet";
    public string? Effort { get; set; } = "low";

    /// <summary>Lead model/effort per task complexity (<see cref="Complexities"/>).</summary>
    public Dictionary<string, LeadTier> ByComplexity { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [Complexities.Trivial] = new LeadTier { Model = "sonnet", Effort = "low" },
        [Complexities.Simple] = new LeadTier { Model = "sonnet", Effort = "low" },
        [Complexities.Moderate] = new LeadTier { Model = "sonnet", Effort = "medium" },
        [Complexities.Complex] = new LeadTier { Model = "opus", Effort = "high" }
    };

    /// <summary>Model used from the 2nd plan attempt onwards.</summary>
    public string? EscalationModel { get; set; } = "opus";

    /// <summary>0 = no limit.</summary>
    public int MaxTurns { get; set; } = 15;

    /// <summary>
    /// `--max-budget-usd` of one planning call; null or 0 = no cap. Plans cost US$ 0.05 to 0.50 on Sonnet and up to about
    /// twice that on the escalation model, so the default only stops a runaway call.
    /// </summary>
    public decimal? MaxBudgetUsd { get; set; } = 2.00m;

    /// <summary>
    /// When the lead runs out of turns, it is asked once more (per job) to answer from what it already read, without
    /// exploring further.
    /// </summary>
    public bool ReplanOnMaxTurns { get; set; } = true;

    /// <summary>Plans in one call without tools, with the files a lexical search of the request points to.</summary>
    public bool LexicalSingleShot { get; set; } = false;

    /// <summary>
    /// Reuses the plan of an earlier job with the same request, base commit, workers and lead model instead of calling
    /// the lead again.
    /// </summary>
    public bool ReusePlans { get; set; } = true;

    /// <summary>How far back (days) a plan can be reused from.</summary>
    public int ReusePlanDays { get; set; } = 7;

    /// <summary>
    /// Claude lead only: the stable part of the prompt (rules, format, repository map) is sent once in a persisted
    /// primer session per repository commit and flags, and each planning call forks it (`--resume --fork-session`), so
    /// the prefix is read from the prompt cache instead of written again. The job that creates a primer pays for it.
    /// </summary>
    public bool Primer { get; set; }

    /// <summary>How long (minutes) a primer is reused; keep it under the prompt-cache lifetime (1 h on subscriptions).</summary>
    public int PrimerTtlMinutes { get; set; } = 50;

    /// <summary>"claude", "codex", "dsh" or "gemini".</summary>
    public string Provider { get; set; } = "claude";

    /// <summary>Lead used when the budget refuses the Claude call; null = no fallback.</summary>
    public string? Fallback { get; set; } = "codex";

    /// <summary>
    /// Optional provider used from the 2nd planning attempt onwards (or immediately when <see cref="EscalatePriorFailure"/>
    /// is true and a direct job already failed), e.g. "claude" when <see cref="Provider"/> is "dsh", "codex" or "gemini".
    /// </summary>
    public string? EscalationProvider { get; set; }

    /// <summary>Starts directly on <see cref="EscalationProvider"/> when planning a job that already failed a direct run.</summary>
    public bool EscalatePriorFailure { get; set; } = true;

    public string? CodexModel { get; set; }

    /// <summary>Optional model override for the Gemini lead (defaults to <see cref="GeminiOptions.Model"/>).</summary>
    public string? GeminiModel { get; set; }

    /// <summary>Allows the Gemini lead to invoke Google Search grounding when needed.</summary>
    public bool GeminiGoogleSearch { get; set; } = true;

    /// <summary>
    /// Most seconds one plan waits for free Gemini models (<see cref="GeminiOptions.FreeTierOnly"/>) when there is a
    /// <see cref="Fallback"/>: overloaded, they stay silent for minutes. 0 = <see cref="TimeoutSeconds"/>.
    /// </summary>
    public int GeminiFreeTimeoutSeconds { get; set; } = 60;

    /// <summary>Runs an external web research pre-step via Gemini Google Search when a prompt mentions external APIs/SDKs/versions.</summary>
    public bool WebResearch { get; set; }

    /// <summary>Maximum characters kept from external web research before injecting into the lead prompt.</summary>
    public int WebResearchMaxChars { get; set; } = 4000;

    /// <summary>DeepSeek model of the dsh lead.</summary>
    public string DshModel { get; set; } = "deepseek-v4-pro";

    /// <summary>Price of <see cref="DshModel"/> (defaults: deepseek-v4-pro, off-peak, 24/11/2026).</summary>
    public ModelPrice DshPrice { get; set; } = new() { CachedInputPerMillion = 0.022m, InputPerMillion = 0.66m, OutputPerMillion = 1.98m };
    public bool RepoMap { get; set; } = true;
    public bool RepoMapSymbols { get; set; } = true;

    /// <summary>true = the lead is run with --exclude-dynamic-system-prompt-sections (current behavior).</summary>
    public bool ExcludeDynamicSections { get; set; } = true;
    public string? FallbackModel { get; set; }
    public int RepoMapMaxChars { get; set; } = 12000;

    /// <summary>A classifier decides whether to skip planning when the request does not say.</summary>
    public bool AutoSkipPlan { get; set; } = true;

    /// <summary>
    /// Adds two signals to the plan-skip classifier: the repository is known (at least <see cref="KnownProjectMinJobs"/>
    /// approved jobs in the last <see cref="KnownProjectDays"/> days) and the prompt asks for no new dependency. With
    /// it on, a short single-action change is run without a plan only when both fire as well, and then also when the
    /// cheap-worker rule (<see cref="RouterOptions.PlanForCheapWorkers"/>) would plan it. The signals are recorded on
    /// every routed change either way (<c>decision.planSignals</c>), so the lead trial measures them before this is on.
    /// </summary>
    public bool PlanSkipSignals { get; set; }

    /// <summary>Approved (completed) change jobs a repository needs to count as known.</summary>
    public int KnownProjectMinJobs { get; set; } = 5;

    /// <summary>How far back (days) approved jobs count for a known repository.</summary>
    public int KnownProjectDays { get; set; } = 90;

    /// <summary>
    /// Worker of a read-only exploration run before the lead of a planned job (e.g. "codex", on its subscription): it
    /// names the relevant files, entry points, test commands and risks, and the lead plans from that handoff. Null = off.
    /// </summary>
    public string? Explorer { get; set; }

    /// <summary>
    /// Share (0 to 1) of the planned jobs that run <see cref="Explorer"/>, drawn at random and recorded on the job
    /// (<c>explorerTrial</c>, with its propensity) so `capataz stats --advisor` compares lead cost, turns and approval
    /// with and without it. 1 = always (no trial); 0 = never.
    /// </summary>
    public double ExplorerTrialRate { get; set; } = 1;

    public int ExplorerTimeoutSeconds { get; set; } = 240;

    /// <summary>Longest explorer handoff put into the lead prompt.</summary>
    public int ExplorerMaxHandoffChars { get; set; } = 4000;

    /// <summary>
    /// When <see cref="Explorer"/> produces a handoff, runs the 1st lead attempt without tools (<c>--tools ""</c>) using
    /// the handoff and relevant file excerpts; falls back to tools on the 2nd attempt if planning fails.
    /// </summary>
    public bool ExplorerSingleShot { get; set; } = true;

    /// <summary>Maximum characters of file excerpts read from the explorer's file list for single-shot planning.</summary>
    public int ExplorerMaxContextChars { get; set; } = 40000;

    public bool EscalateSkipPlanFailures { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Keeps the start of the lead prompt stable between runs so the provider cache is reused.</summary>
    public bool StablePrefix { get; set; } = true;

    /// <summary>
    /// Reads the plan while the Claude lead writes it (<c>--include-partial-messages</c>) and starts each root subtask
    /// (no dependsOn, valid on its own, sharing no file with an earlier subtask) as soon as it is complete, once the plan
    /// has said it is not atomic and has more than one subtask. The final plan keeps an early subtask that it has
    /// unchanged and still a root; any other is cancelled and its branch deleted (<c>plan.early_discarded</c>).
    /// Not for questions or plans to approve. Off by default.
    /// </summary>
    public bool StreamPlan { get; set; }
}
