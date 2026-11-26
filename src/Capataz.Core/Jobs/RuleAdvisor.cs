using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public sealed record AdvisorInput(string Prompt, string? Conversation, IReadOnlyList<WorkerEntry> Eligible, RouteSignals Signals);

public sealed record AdvisorSuggestion(string Exit, string Worker, string? Effort, string Rule);

public static class RuleAdvisor
{
    public static AdvisorSuggestion Suggest(AdvisorInput input) => throw new NotImplementedException();
}
