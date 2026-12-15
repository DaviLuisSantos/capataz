using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <param name="RuleWorker">
/// The worker already chosen by rule (<see cref="RouterOptions.WorkerByRules"/>): when it is among the candidates that
/// can run, the router only classifies the request and keeps it.
/// </param>
/// <param name="SkipSignals">
/// The plan-skip signals of the request, given only with <see cref="Capataz.Core.LeadOptions.PlanSkipSignals"/> on: when
/// they all fire, the cheap-worker rule does not force a plan (see <see cref="ClaudeRouter.WithPlanForCheapWorker"/>).
/// </param>
public sealed record RouteRequest(string Prompt, string RepoPath, IReadOnlyList<string> Candidates, bool ForceClaude, string? PreviousPrompt = null,
    bool AutoWorkers = true, string? Conversation = null, string? PreviousWorker = null, string? RuleWorker = null,
    PlanSignals? SkipSignals = null, string? JobId = null /* the job being routed, for records only */);

/// <summary>
/// The most pressing of a worker's subscription limits. <see cref="Paced"/> is its usage less the slack of the time
/// already gone in the window (see <see cref="Capataz.Core.Budget.QuotaPace"/>); <see cref="UnderPace"/> says every
/// window of the worker would leave quota unused at its reset.
/// </summary>
public sealed record QuotaSignal(string Worker, double UsedPercent, string Window, DateTimeOffset? ResetsAt,
    double? Paced = null, bool UnderPace = false, double? Elapsed = null, double? HeldPoints = null)
{
    /// <summary>What the warn and avoid levels are compared with.</summary>
    public double PacedPercent => Paced ?? UsedPercent;
}

/// <summary>Past runs of a worker, for questions or changes, in this repository or in all of them.</summary>
public sealed record HistorySignal(string Worker, bool Question, bool ThisRepo, int Runs, int Succeeded, long MedianDurationMs,
    double WilsonLow = 0, double WilsonHigh = 1);

public sealed record RouteSignals(IReadOnlyList<QuotaSignal> Quotas, IReadOnlyList<HistorySignal> History,
    IReadOnlyList<string>? UnknownQuota = null) // workers with a QuotaScope whose source failed to give a reading
{
    public static readonly RouteSignals Empty = new([], []);
}

/// <summary>A worker left out of an automatic choice, and why (a WorkerExclusions reason).</summary>
public sealed record ExcludedWorker(string Worker, string Reason, double? UsedPercent = null, DateTimeOffset? ResetsAt = null);

public interface IRouteSignals
{
    Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct);
}

public interface IWorkerHistory
{
    Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct);
}

/// <summary>
/// What the past says of one effort of an arm for this kind of task: Runs and Succeeded are weighted by age, Mean is the
/// expected success rate, shrunk to the arm's own.
/// </summary>
public sealed record EffortEstimate(string ArmId, string Effort, double Runs, double Succeeded, double Mean);

/// <summary>
/// What the bandit saw and suggested; <see cref="Applied"/> when its arm was the one used. <see cref="Efforts"/> is only
/// recorded: neither the arm nor the effort of the job is chosen by it. Null when no eligible arm has runs with a known effort.
/// </summary>
public sealed record BanditTrace(string PolicyVersion, IReadOnlyList<string> EligibleArms,
    IReadOnlyDictionary<string, double> Propensities, string SuggestedArm, double SuggestedPropensity, bool Applied,
    string TaskKind, string RepoKey, int PromptChars, IReadOnlyList<EffortEstimate>? Efforts = null);

/// <summary>
/// The draw of <see cref="RouterOptions.PlanTrialRate"/> for a change the cheap-worker rule would plan: the arm taken
/// ("lead" or "direct") and the probability it had.
/// </summary>
public sealed record PlanTrial(string Arm, double Propensity)
{
    public const string Lead = "lead", Direct = "direct";
}

/// <summary>
/// What the plan-skip classifier saw in a change request (see <see cref="PlanHeuristic"/>): the prompt is short and
/// single-action, the repository is known (at least the configured number of approved jobs; <see cref="ApprovedJobs"/>
/// of them) and the prompt asks for no new dependency. Recorded on the decision so the lead trial
/// (<see cref="RouterOptions.PlanTrialRate"/>) can be split by the signals that fired.
/// </summary>
public sealed record PlanSignals(bool ShortPrompt, bool KnownProject, int ApprovedJobs, bool NoNewDependency)
{
    public const string ShortPromptName = "short_prompt", KnownProjectName = "known_project", NoNewDependencyName = "no_new_dependency";

    /// <summary>Every signal fired: the plan may be skipped when <see cref="Capataz.Core.LeadOptions.PlanSkipSignals"/> is on.</summary>
    public bool AllowSkip => ShortPrompt && KnownProject && NoNewDependency;

    /// <summary>The names of the signals that fired, in a fixed order.</summary>
    public IReadOnlyList<string> Fired =>
    [
        .. ShortPrompt ? [ShortPromptName] : Array.Empty<string>(),
        .. KnownProject ? [KnownProjectName] : Array.Empty<string>(),
        .. NoNewDependency ? [NoNewDependencyName] : Array.Empty<string>(),
    ];
}

/// <summary>
/// The draw of <see cref="Capataz.Core.LeadOptions.ExplorerTrialRate"/> for a planned job: whether a read-only explorer
/// (<see cref="Worker"/>) ran before the lead ("explorer") or not ("none"), and the probability of that arm.
/// </summary>
public sealed record ExplorerTrial(string Arm, double Propensity, string Worker)
{
    public const string Explorer = "explorer", None = "none";

    /// <summary>
    /// The draw for a planned job; null when the explorer is off (<see cref="Capataz.Core.LeadOptions.Explorer"/> empty or
    /// a rate of 0) or the job does not go through the lead.
    /// </summary>
    public static ExplorerTrial? Draw(Capataz.Core.LeadOptions options, bool planned, Random rng)
    {
        if (!planned || string.IsNullOrWhiteSpace(options.Explorer))
            return null;
        var worker = options.Explorer.Trim();
        var rate = double.IsNaN(options.ExplorerTrialRate) ? 0 : Math.Clamp(options.ExplorerTrialRate, 0, 1);
        if (rate <= 0)
            return null;
        if (rate >= 1)
            return new ExplorerTrial(Explorer, 1, worker);
        return rng.NextDouble() < rate
            ? new ExplorerTrial(Explorer, rate, worker)
            : new ExplorerTrial(None, 1 - rate, worker);
    }
}

/// <summary>One call the router made to one of its providers; <see cref="Error"/> is null when it answered.</summary>
public sealed record RouteAttempt(string Provider, string? Model, long DurationMs, decimal? CostUsd, string? Error);

/// <param name="PlanSignals">What the plan-skip classifier saw in a change request; null for older or non-change jobs.</param>
/// <param name="Attempts">Every provider the router tried, in order; null when the router model was not called.</param>
public sealed record RouteDecision(bool Question, string Worker, string? Model, string? Effort, bool Plan,
    string Reason, string Source /* "haiku" | "rules" */, bool AutoWorkers = true, LeadUsage? Usage = null,
    string? Exit = null /* "answer" | "direct" | "plan" */, BanditTrace? Bandit = null, PlanTrial? PlanTrial = null,
    PlanSignals? PlanSignals = null, IReadOnlyList<RouteAttempt>? Attempts = null,
    IReadOnlyList<ExcludedWorker>? Excluded = null, string? Complexity = null);

public interface IRouter
{
    Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct);
}
