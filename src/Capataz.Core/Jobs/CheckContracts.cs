using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Verification;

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

    /// <summary>The paths added or changed between two commits, written like those of <see cref="ListFilesAsync"/>.</summary>
    Task<IReadOnlyList<string>> ChangedFilesAsync(string repo, string from, string to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// What the job did in <paramref name="commit"/>, apart from the commits of the user that were brought into it meanwhile.
    /// </summary>
    async Task<JobChanges> JobChangesAsync(JobCreated job, string commit, CancellationToken ct) =>
        new(await ChangedFilesAsync(job.RepoPath, job.BaseCommit, commit, ct).ConfigureAwait(false), [],
            await ListFilesAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false));

    /// <summary>What the setup of the project put in the worktrees of the job where its outputs go, and no commit took.</summary>
    IReadOnlyList<string> LeftBySetup(string jobId) => [];

    /// <summary>Writes files of a commit into <paramref name="folder"/>, as a checkout would, under their paths.</summary>
    Task ExportAsync(string repo, string commit, IReadOnlyList<string> files, string folder, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The content of the text files of a commit, one after the other.</summary>
    Task<CommitText> ReadTextsAsync(string repo, string commit, CancellationToken ct) => Task.FromResult(new CommitText("", 0));
}

/// <param name="Changed">The files the job added or changed: one that is as the user left it is not here.</param>
/// <param name="Deleted">The files of the user that the job took out, or renamed.</param>
/// <param name="Users">The files the user had, in the commit the job started from or in later ones that were brought in.</param>
public sealed record JobChanges(IReadOnlyList<string> Changed, IReadOnlyList<string> Deleted, IReadOnlyList<string> Users);

/// <param name="LeftOut">Text files too large to be in <paramref name="Text"/>.</param>
/// <param name="Documents">Files that hold text in a format nothing here reads: PDF and Office.</param>
public sealed record CommitText(string Text, int LeftOut, int Documents = 0);

/// <summary><paramref name="Passed"/>: no blocking stage failed.</summary>
public sealed record CheckRun(bool Passed, bool Cancelled, IReadOnlyList<CheckFinished> Stages);

/// <summary>A commit a repair made after the verification of the integration.</summary>
/// <param name="Tested">The repair engine already ran the job's test command on it, and it passed with <paramref name="Output"/>.</param>
public sealed record RepairedCommit(string Commit, bool Tested, IReadOnlyList<string> Output)
{
    /// <summary>What a successful repair left; the engine verifies its commit with the command of the request.</summary>
    internal static RepairedCommit Of(JobCreated job, RepairRequest request, RepairOutcome outcome) => new(
        outcome.Commit!,
        !string.IsNullOrWhiteSpace(job.TestCommand)
            && string.Equals(request.VerifyCommand.Trim(), job.TestCommand.Trim(), StringComparison.Ordinal),
        outcome.LastOutput);
}

/// <summary>What the steps after the verification may do to the integration branch.</summary>
/// <param name="Repair">Runs a repair; the commit of a successful one is the branch's new tip.</param>
/// <param name="Test">Holds a repaired commit to the job's test command; null when the job has none.</param>
/// <param name="Undone">The production files of the workers, changed at the first commit, that the second brought back to the job's base.</param>
/// <param name="RollBack">
/// Moves a branch of a repository back to a commit (third argument). With the commit being discarded (fourth), only when it is the
/// tip; without it, only when the tip descends from the commit. False when the branch was left where it is. Not cancellable: a
/// cancelled job must not keep a discarded commit either.
/// </param>
public sealed record BranchRepairs(
    Func<RepairRequest, CancellationToken, Task<RepairOutcome>> Repair,
    Func<JobDelivery, RepairedCommit, CancellationToken, Task<VerificationResult?>> Test,
    Func<JobCreated, string, string, CancellationToken, Task<IReadOnlyList<string>>> Undone,
    Func<string, string, string, string?, Task<bool>> RollBack);

/// <summary>A non-null <paramref name="Commit"/> means the delivery was accepted.</summary>
/// <param name="Stages">The stages of the run that accepted the delivery; null when none ran.</param>
/// <param name="Cause">What the user must fix first, when the repair said so (<see cref="RepairOutcome.Cause"/>).</param>
/// <param name="RepairReason">Why the failed repair stopped (<see cref="RepairOutcome.LastReason"/>).</param>
public sealed record CheckStepResult(string? Commit, bool Cancelled, string? FailureDetail, IReadOnlyList<string> LastOutput,
    IReadOnlyList<CheckFinished>? Stages = null, string? Cause = null, string? RepairReason = null);
