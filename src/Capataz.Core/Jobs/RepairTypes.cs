using Microsoft.Extensions.Logging;
using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>SubtaskMaxSteps: the worker hit its step limit; its partial work (if any) is already on the branch.</summary>
public enum RepairKind { SubtaskBuild, SubtaskNoChanges, IntegrationConflict, IntegrationTest, SubtaskMaxSteps, CriticFeedback, CheckFindings, VisualFeedback }

/// <summary>
/// Branch is where the repair is committed (subtask or integration branch). For IntegrationConflict, MergeBranch is the branch whose merge conflicted.
/// <paramref name="Model"/> and <paramref name="Effort"/> are the settings the repaired worker ran with (the policy's planned
/// model and effort of the first attempt); <paramref name="AllowedWorkers"/> and <paramref name="ForceClaude"/> are the job's own
/// budget context, so the engine does not have to infer them from the job's events (null = read from the job's created event).
/// <paramref name="FailedCheck"/> is what the stage said of the branch's tip, for a stage that reports findings: the verify command
/// is then that stage's, and an attempt that leaves it worse (<see cref="CheckScore"/>) is taken off the branch.
/// <paramref name="PromoteWarnings"/> are the rules whose warnings block in that stage: without them an attempt would look better than it is.
/// <paramref name="CheckParse"/> is how that stage reads its output (<see cref="Kinds.CheckStage.Parse"/>).
/// <paramref name="Frames"/> are the frames that stage measures (<see cref="Kinds.CheckStage.Frames"/>).
/// <paramref name="Misplaced"/> are the files the findings ask to move, which a worker can only leave empty: those are deleted.
/// <paramref name="Sides"/> are the subtasks whose work conflicts: whoever repairs is none of their workers when there is another.
/// <paramref name="HoldsAccepted"/>: a commit already accepted waits for this repair, so the quota is waited for only for a while.
/// <paramref name="Trail"/> follows what the attempts leave on the branch, for a caller that may have to take it back.
/// </summary>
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
    string? MergeBranch,
    string? Model = null,
    string? Effort = null,
    IReadOnlyList<string>? AllowedWorkers = null,
    bool? ForceClaude = null,
    string? BaseCommit = null,
    CheckFinished? FailedCheck = null,
    IReadOnlyList<string>? PromoteWarnings = null,
    string? CheckParse = null,
    BranchTrail? Trail = null,
    IReadOnlyList<string>? Misplaced = null,
    IReadOnlyList<ConflictSide>? Sides = null,
    Media.StageFrames? Frames = null,
    bool HoldsAccepted = false);

/// <summary>One of the subtasks whose work conflicts.</summary>
public sealed record ConflictSide(string Title, string Goal, string Worker);

/// <summary>
/// The commit the caller of a repair and its attempts left on the branch, also when the repair throws. An attempt that starts from
/// another one found the work of somebody else there and does not advance it, so <see cref="Tip"/> never stands for that work.
/// </summary>
public sealed class BranchTrail(string tip)
{
    public string Tip { get; private set; } = tip;

    public void Advance(string? from, string? to)
    {
        if (to is not null && string.Equals(from, Tip, StringComparison.OrdinalIgnoreCase))
            Tip = to;
    }
}

/// <summary>An attempt that failed the verification or ran out of time, as the next ones are told of it.</summary>
/// <param name="ApproachSummary">What it changed and what it said it did.</param>
/// <param name="FailureHash">Two attempts with the same one failed in the same way (<see cref="Verification.FailureFingerprint"/>); empty when no check ran.</param>
/// <param name="RootCause">The first failure of the check or, without one, why the attempt ended.</param>
public sealed record DeadEndEntry(
    string Worker, string ModelFamily, string ApproachSummary, string FailureHash, string RootCause);

/// <summary>The dead ends of a repair, as text for a prompt.</summary>
public static class DeadEndLedger
{
    private const int MaxChars = 3_000;
    private const int MaxEntryChars = 700;

    /// <summary>One line each, the latest last; the oldest are left out when they do not fit. Null when there is none.</summary>
    public static string? Render(IReadOnlyList<DeadEndEntry>? entries)
    {
        if (entries is not { Count: > 0 })
            return null;
        var lines = new List<string>();
        var size = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries.Reverse())
        {
            // The same failure again says more than its text would: the hash itself means nothing to a model.
            var repeats = e.FailureHash.Length > 0 && entries.TakeWhile(o => !ReferenceEquals(o, e)).Any(o => o.FailureHash == e.FailureHash);
            var line = $"- {e.Worker} ({e.ModelFamily}): {e.ApproachSummary} -> {(repeats ? "the same failure as before: " : "")}{e.RootCause}"
                .ReplaceLineEndings(" ");
            if (line.Length > MaxEntryChars)
                line = line[..(MaxEntryChars - 3)] + "...";
            if (!seen.Add(line))
                continue;
            if (size + line.Length + 1 > MaxChars)
                break;
            size += line.Length + 1;
            lines.Add(line);
        }
        lines.Reverse();
        return string.Join('\n', lines);
    }
}

/// <summary>Reason is "needs_human" when the repair failed.</summary>
/// <param name="Cause">What the user must fix for a repair to work (<see cref="Workers.WorkerFailures.ClaudeLoginExpired"/>); null when there is none.</param>
/// <param name="BestCommit">With <see cref="RepairRequest.FailedCheck"/>, the tip a failed repair left when the stage says it is better than the start.</param>
/// <param name="OriginalsChanged">A file of the user's folder changed during the repair (<see cref="Git.LinkedOriginals"/>); the cause names it.</param>
/// <param name="LastReason">
/// Why a failed repair stopped: what its last attempt failed with and the rungs the policy or the budget refused. With
/// <paramref name="NoChanges"/>, why the worker said nothing needed changing.
/// </param>
/// <param name="NoChanges">It succeeded without a commit: the worker said the subtask needs no change.</param>
/// <param name="DoneOutside">With <paramref name="NoChanges"/>: the worker says it did what was asked outside the repository.</param>
/// <param name="DeadEnds">What a failed repair tried, for whoever goes on with the work; null when nothing was tried.</param>
public sealed record RepairOutcome(
    bool Succeeded,
    string? Commit,
    int RungUsed,
    int ClaudeCalls,
    IReadOnlyList<string> LastOutput,
    TokenUsage? Tokens,
    decimal CostUsd,
    decimal EscalationCostUsd,
    string? Reason,
    string? Cause = null,
    bool OriginalsChanged = false,
    string? BestCommit = null,
    string? LastReason = null,
    bool NoChanges = false,
    IReadOnlyList<DeadEndEntry>? DeadEnds = null,
    bool DoneOutside = false);

public interface IRepairEngine
{
    Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct);
}
