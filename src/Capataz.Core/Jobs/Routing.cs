using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <param name="RuleWorker">
/// The worker already chosen by rule (<see cref="RouterOptions.WorkerByRules"/>): when it is among the candidates that
/// can run, the router only classifies the request and keeps it.
/// </param>
public sealed record RouteRequest(string Prompt, string RepoPath, IReadOnlyList<string> Candidates, bool ForceClaude, string? PreviousPrompt = null,
    bool AutoWorkers = true, string? Conversation = null, string? PreviousWorker = null, string? RuleWorker = null);

/// <summary>
/// The most pressing of a worker's subscription limits. <see cref="Paced"/> is its usage less the slack of the time
/// already gone in the window (see <see cref="Capataz.Core.Budget.QuotaPace"/>); <see cref="UnderPace"/> says every
/// window of the worker would leave quota unused at its reset.
/// </summary>
public sealed record QuotaSignal(string Worker, double UsedPercent, string Window, DateTimeOffset? ResetsAt,
    double? Paced = null, bool UnderPace = false)
{
    /// <summary>What the warn and avoid levels are compared with.</summary>
    public double PacedPercent => Paced ?? UsedPercent;
}

/// <summary>Past runs of a worker, for questions or changes, in this repository or in all of them.</summary>
public sealed record HistorySignal(string Worker, bool Question, bool ThisRepo, int Runs, int Succeeded, long MedianDurationMs,
    double WilsonLow = 0, double WilsonHigh = 1);

public sealed record RouteSignals(IReadOnlyList<QuotaSignal> Quotas, IReadOnlyList<HistorySignal> History)
{
    public static readonly RouteSignals Empty = new([], []);
}

public interface IRouteSignals
{
    Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct);
}

public interface IWorkerHistory
{
    Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct);
}

/// <summary>What the bandit saw and suggested; <see cref="Applied"/> when its arm was the one used.</summary>
public sealed record BanditTrace(string PolicyVersion, IReadOnlyList<string> EligibleArms,
    IReadOnlyDictionary<string, double> Propensities, string SuggestedArm, double SuggestedPropensity, bool Applied,
    string TaskKind, string RepoKey, int PromptChars);

/// <summary>
/// The draw of <see cref="RouterOptions.PlanTrialRate"/> for a change the cheap-worker rule would plan: the arm taken
/// ("lead" or "direct") and the probability it had.
/// </summary>
public sealed record PlanTrial(string Arm, double Propensity)
{
    public const string Lead = "lead", Direct = "direct";
}

public sealed record RouteDecision(bool Question, string Worker, string? Model, string? Effort, bool Plan,
    string Reason, string Source /* "haiku" | "rules" */, bool AutoWorkers = true, LeadUsage? Usage = null,
    string? Exit = null /* "answer" | "direct" | "plan" */, BanditTrace? Bandit = null, PlanTrial? PlanTrial = null);

public interface IRouter
{
    Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct);
}
