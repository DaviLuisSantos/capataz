using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

public enum CallRole { Route, Lead, Subtask, Repair }

public sealed record PolicyRequest(CallRole Role, string JobId, string? SubtaskId, int Attempt, int Rung,
    string PlannedWorker, string? PlannedModel, string? PlannedEffort, IReadOnlyList<string> AllowedWorkers,
    bool ForceClaude, string PlannedReason);

public sealed record PolicyChoice(bool Proceed, RouteResolution Route, string? StopReason = null);

public interface IModelPolicy
{
    Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct);
}
