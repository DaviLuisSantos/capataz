using Microsoft.Extensions.Logging;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>SubtaskMaxSteps: the worker hit its step limit; its partial work (if any) is already on the branch.</summary>
public enum RepairKind { SubtaskBuild, SubtaskNoChanges, IntegrationConflict, IntegrationTest, SubtaskMaxSteps, CriticFeedback }

/// <summary>Branch is where the repair is committed (subtask or integration branch). For IntegrationConflict, MergeBranch is the branch whose merge conflicted.</summary>
public sealed record RepairRequest(
    string JobId,
    string? SubtaskId,
    RepairKind Kind,
    string RepoPath,
    string Branch,
    string OriginalPrompt,
    string RepairedWorkerName,
    string VerifyCommand,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> FailureOutputTail,
    IReadOnlyList<string> ConflictFiles,
    string? MergeBranch);

/// <summary>Reason is "needs_human" when the repair failed.</summary>
public sealed record RepairOutcome(
    bool Succeeded,
    string? Commit,
    int RungUsed,
    int ClaudeCalls,
    IReadOnlyList<string> LastOutput,
    TokenUsage? Tokens,
    decimal CostUsd,
    decimal EscalationCostUsd,
    string? Reason);

public interface IRepairEngine
{
    Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct);
}
