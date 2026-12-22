using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Runs one subtask as a task. Writes <c>subtask.scheduled</c> before queueing the task.</summary>
public interface ISubtaskRunner
{
    Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct);
}

public sealed record SubtaskRunRequest(
    string JobId,
    Subtask Subtask,
    string RepoPath,
    string JobPrompt,
    string BaseRef,
    string BaseCommit,
    string Branch,
    IReadOnlyList<string> MergeBranches,
    string? BuildCommand,
    int TimeoutSeconds,
    bool Question = false,
    string? RepoMap = null,
    string? Model = null,
    string? Effort = null,
    string? Context = null,
    RouteResolution? Route = null,
    bool WholeJob = false,
    bool ReproTest = false,
    string? Memory = null,
    string? Handoff = null,
    string? DependencyReports = null,
    string? ProjectContext = null,
    bool Chat = false,
    string? ContextPacket = null,
    string? WorkerRules = null,
    IReadOnlyList<string>? ContractFiles = null,
    bool ContractOwner = false);

public sealed record SubtaskOutcome(
    string SubtaskId, string TaskId, bool Succeeded, string? Reason, string? Commit, bool NoChanges = false,
    string? Report = null, IReadOnlyList<string>? ChangedFiles = null);
