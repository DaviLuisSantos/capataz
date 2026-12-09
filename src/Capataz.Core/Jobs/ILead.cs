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
    string? Memory = null);

/// <summary>A null <see cref="Plan"/> means the answer was unreadable; <see cref="Error"/> says why.</summary>
public sealed record LeadResult(Plan? Plan, string? Error, LeadUsage Usage);
