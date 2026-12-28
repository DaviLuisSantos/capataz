using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>The planner that breaks a job prompt into subtasks. It never edits the repository.</summary>
public interface ILead
{
    string Name { get; }

    /// <summary>False while the provider cannot plan (not enabled, no key): it is never the next lead after a failure.</summary>
    bool IsAvailable => true;

    /// <summary>False when the reserve lead takes the attempt at once; a lead that is true here and cannot plan fails its own attempt.</summary>
    bool CanStart => true;

    /// <summary>
    /// The model this lead plans with on its first attempt, from the current options; part of the key of a reused plan.
    /// </summary>
    string? ConfiguredModel(CapatazOptions root) => root.Lead.Model;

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
    string? ReferencedFiles = null,
    string? KindRules = null /* what the job's kind asks of the plan; null for code */,
    IReadOnlyList<string>? CentralFiles = null /* CouplingMap.Central; null when Swarm:Mode is off */,
    bool NoTools = false /* the lead is one call to a model: it cannot open or search the repository */,
    string? Amendment = null /* asks for new subtasks of a running plan, see AmendmentPrompt; replaces the whole prompt of a plan */,
    string? Standards = null /* RepoStandardsLoader.Catalog; null when RepoStandards is off and for a question */,
    string? Sessions = null /* BoardNote.Text: the other sessions of the project; null when there is none */,
    TeamProfile? Team = null);

/// <summary>
/// A null <see cref="Plan"/> means the answer was unreadable; <see cref="Error"/> says why. <see cref="HitMaxTurns"/>:
/// the lead ran out of turns before answering. <see cref="ModelOnly"/>: the failure is of the one model tried, so another
/// lead takes the plan but the provider is not marked as failing.
/// </summary>
public sealed record LeadResult(Plan? Plan, string? Error, LeadUsage Usage, bool HitMaxTurns = false, bool ModelOnly = false);
