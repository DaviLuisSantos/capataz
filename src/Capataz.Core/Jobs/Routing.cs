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
/// <param name="PlanTrial">False keeps the request out of the draw of <see cref="RouterOptions.PlanTrialRate"/>.</param>
public sealed record RouteRequest(string Prompt, string RepoPath, IReadOnlyList<string> Candidates, bool ForceClaude, string? PreviousPrompt = null,
    bool AutoWorkers = true, string? Conversation = null, string? PreviousWorker = null, string? RuleWorker = null,
    PlanSignals? SkipSignals = null, string? JobId = null /* the job being routed, for records only */,
    bool PlanTrial = true);

public interface IWorkerHistory
{
    Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct);
}

public interface IRouter
{
    Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct);
}
