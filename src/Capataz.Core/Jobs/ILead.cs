using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>The planner that breaks a job prompt into subtasks. It never edits the repository.</summary>
public interface ILead
{
    string Name { get; }

    Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct);
}

public sealed record LeadRequest(
    string RepoPath,
    string Prompt,
    IReadOnlyList<string> AllowedWorkers,
    string? BuildCommand,
    string? PreviousError,
    string? Model = null,
    string? RepoMap = null,
    string? PriorFailure = null,
    string? Signals = null,
    bool ReproTest = false,
    Func<string, ValueTask>? OnLine = null,
    string? Memory = null,
    bool OutOfTurns = false,
    string? Explorer = null,
    IReadOnlyList<string>? ProtectedPaths = null,
    bool SingleShot = false,
    string? WebResearch = null,
    bool ExecutesPlan = false,
    IReadOnlyList<string>? SimpleWorkers = null /* the allowed workers that are WorkerEntry.SimpleOnly */,
    string? Effort = null,
    string? ProjectContext = null,
    string? Complexity = null /* one of Complexities; null when the router gave none */,
    string? ReferencedFiles = null);

/// <summary>
/// A null <see cref="Plan"/> means the answer was unreadable; <see cref="Error"/> says why. <see cref="HitMaxTurns"/>:
/// the lead ran out of turns before answering. <see cref="ModelOnly"/>: the failure is of the one model tried, so another
/// lead takes the plan but the provider is not marked as failing.
/// </summary>
public sealed record LeadResult(Plan? Plan, string? Error, LeadUsage Usage, bool HitMaxTurns = false, bool ModelOnly = false);
