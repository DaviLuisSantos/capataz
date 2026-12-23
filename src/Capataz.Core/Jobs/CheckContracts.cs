using Capataz.Core.Events;
using Capataz.Core.Kinds;

namespace Capataz.Core.Jobs;

public sealed record StageRun(bool Passed, int ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration, string StdOut,
    IReadOnlyList<string> OutputTail);

/// <summary>Runs one stage on a commit.</summary>
public interface IStageRunner
{
    /// <param name="afterRun">Receives the worktree before it is cleaned up.</param>
    Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
        Func<string, CancellationToken, Task>? afterRun, CancellationToken ct);

    Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct);

    /// <summary>The paths of the commit, relative and with forward slashes.</summary>
    Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary><paramref name="Passed"/>: no blocking stage failed.</summary>
public sealed record CheckRun(bool Passed, bool Cancelled, IReadOnlyList<CheckFinished> Stages);

/// <summary>A non-null <paramref name="Commit"/> means the delivery was accepted.</summary>
/// <param name="Stages">The stages of the run that accepted the delivery; null when none ran.</param>
/// <param name="Cause">What the user must fix first, when the repair said so (<see cref="RepairOutcome.Cause"/>).</param>
public sealed record CheckStepResult(string? Commit, bool Cancelled, string? FailureDetail, IReadOnlyList<string> LastOutput,
    IReadOnlyList<CheckFinished>? Stages = null, string? Cause = null);
