using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

public sealed record RouteRequest(string Prompt, string RepoPath, IReadOnlyList<string> Candidates, bool ForceClaude, string? PreviousPrompt = null);

public sealed record RouteDecision(bool Question, string Worker, string? Model, string? Effort, bool Plan,
    string Reason, string Source /* "haiku" | "rules" */, bool AutoWorkers = true, LeadUsage? Usage = null);

public interface IRouter
{
    Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct);
}
