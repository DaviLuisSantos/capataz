using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs the job's test command against the integration commit, in a clean worktree, with a timeout.</summary>
public sealed class JobVerifier(Verifier verifier, WorktreeManager worktrees, IEventStore store, IOptions<CapatazOptions> options, DataPaths paths)
{
    private static readonly string[] DocsExtensions = [".md", ".markdown", ".txt", ".rst", ".adoc"];

    /// <summary>
    /// Returns true when <paramref name="changedFiles"/> is non-empty and every path (normalized to forward slashes)
    /// is a documentation/plain-text file.
    /// </summary>
    public static bool IsDocsOnlyChange(IReadOnlyList<string> changedFiles)
    {
        if (changedFiles is null || changedFiles.Count == 0)
            return false;

        foreach (var file in changedFiles)
        {
            var normalized = file.Replace('\\', '/');
            if (!DocsExtensions.Any(ext => normalized.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true when <paramref name="changedFiles"/> is non-empty and every path (normalized to forward slashes)
    /// starts with "src/Capataz.Web/".
    /// </summary>
    public static bool IsWebOnlyChange(IReadOnlyList<string> changedFiles)
    {
        if (changedFiles is null || changedFiles.Count == 0)
            return false;

        foreach (var file in changedFiles)
        {
            var normalized = file.Replace('\\', '/');
            if (!normalized.StartsWith("src/Capataz.Web/", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Gets the changed files between <paramref name="baseCommit"/> and <paramref name="commit"/> in <paramref name="repoPath"/>.
    /// </summary>
    private static async Task<IReadOnlyList<string>> GetChangedFilesAsync(
        WorktreeManager worktrees, string repoPath, string baseCommit, string commit, CancellationToken ct)
    {
        var nameStatus = await worktrees.DiffNameStatusAsync(repoPath, baseCommit, commit, ct).ConfigureAwait(false);
        return ChangedPaths(nameStatus);
    }

    private static List<string> ChangedPaths(string nameStatus)
    {
        var result = new List<string>();
        foreach (var line in nameStatus.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length > 0)
                result.Add(parts[^1].Replace('\\', '/'));
        }
        return result;
    }

    /// <param name="overlay">Existing tests to bring back from the base before the command runs (see <see cref="TestGuard"/>).</param>
    /// <param name="baseCommit">Optional base commit to compute the diff and enable web-only optimization.</param>
    public async Task<VerificationResult> VerifyAsync(
        string jobId, string repoPath, string commit, string testCommand, CancellationToken ct, TestOverlay? overlay = null, string? baseCommit = null)
    {
        // Web-only and docs-only optimizations: when the command is "dotnet test", inspect the diff once.
        var effectiveCommand = testCommand;
        var docsOnly = false;
        if (!string.IsNullOrWhiteSpace(baseCommit) && IsDotnetTestCommand(testCommand))
        {
            var changedFiles = await GetChangedFilesAsync(worktrees, repoPath, baseCommit, commit, ct).ConfigureAwait(false);
            if (IsDocsOnlyChange(changedFiles))
                docsOnly = true;
            else if (IsWebOnlyChange(changedFiles) && File.Exists(Path.Combine(repoPath, "src", "Capataz.Web", "package.json")))
                effectiveCommand = "npm --prefix src/Capataz.Web run build";
        }

        var repair = options.Value.Repair;
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(effectiveCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);

        if (docsOnly)
        {
            string[] docsTail = ["Skipped test command: docs-only change."];
            await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
                new JobVerifyFinished(true, 0, false, docsTail), scope, CancellationToken.None)
                .ConfigureAwait(false);
            return new VerificationResult(true, 0, false, false, TimeSpan.Zero, docsTail);
        }

        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}");
        var result = await verifier.VerifyAsync(
            repoPath, commit, verifyPath, effectiveCommand,
            TimeSpan.FromSeconds(repair.JobVerifyTimeoutSeconds),
            _ => ValueTask.CompletedTask,
            ct, overlay).ConfigureAwait(false);

        var tail = repair.OutputTailLines > 0 ? result.OutputTail.TakeLast(repair.OutputTailLines).ToArray() : [];
        result = result with { OutputTail = tail };
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(result.Passed, result.ExitCode, result.TimedOut, tail), scope, CancellationToken.None)
            .ConfigureAwait(false);
        return result;
    }

    private static bool IsDotnetTestCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        // Match "dotnet test" as a command (not part of another word)
        var trimmed = command.Trim();
        return trimmed.StartsWith("dotnet test", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains(" dotnet test", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets a verification slot ready for <paramref name="commit"/> ahead of the real run (see
    /// <see cref="Verifier.PrewarmAsync"/>). Writes no event; best effort.
    /// </summary>
    public Task PrewarmAsync(string jobId, string repoPath, string commit, string? command, CancellationToken ct) =>
        verifier.PrewarmAsync(repoPath, commit, paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}"), command, ct);

    /// <summary>
    /// Records a verification already made of <paramref name="commit"/> with the same command (by the repair engine or
    /// the race arbiter) without running it again: job.verify.started and job.verify.finished with <c>Reused</c>.
    /// A caller whose commit needs a <see cref="TestOverlay"/> must not reuse a run made without it: it verifies again.
    /// </summary>
    public async Task<VerificationResult> ReuseAsync(string jobId, string commit, string testCommand, VerificationResult verified)
    {
        var repair = options.Value.Repair;
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(testCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);

        var tail = repair.OutputTailLines > 0 ? verified.OutputTail.TakeLast(repair.OutputTailLines).ToArray() : [];
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(verified.Passed, verified.ExitCode, verified.TimedOut, tail, Reused: true), scope, CancellationToken.None)
            .ConfigureAwait(false);
        return verified with { OutputTail = tail };
    }

    /// <summary>Same as <see cref="VerifyAsync"/>, in the worktree <c>job-{id8}-{slot}</c>, writing no event.</summary>
    /// <param name="baseCommit">Optional base commit to compute the diff and enable web-only optimization.</param>
    public async Task<VerificationResult> VerifyQuietAsync(
        string jobId, string repoPath, string commit, string command, string slot, CancellationToken ct, TestOverlay? overlay = null, string? baseCommit = null)
    {
        var effectiveCommand = command;
        if (!string.IsNullOrWhiteSpace(baseCommit) && IsDotnetTestCommand(command))
        {
            var changedFiles = await GetChangedFilesAsync(worktrees, repoPath, baseCommit, commit, ct).ConfigureAwait(false);
            if (IsDocsOnlyChange(changedFiles))
                return new VerificationResult(true, 0, false, false, TimeSpan.Zero, ["Skipped test command: docs-only change."]);
            if (IsWebOnlyChange(changedFiles) && File.Exists(Path.Combine(repoPath, "src", "Capataz.Web", "package.json")))
            {
                effectiveCommand = "npm --prefix src/Capataz.Web run build";
            }
        }

        var repair = options.Value.Repair;
        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}-{slot}");
        var result = await verifier.VerifyAsync(
            repoPath, commit, verifyPath, effectiveCommand,
            TimeSpan.FromSeconds(repair.JobVerifyTimeoutSeconds),
            _ => ValueTask.CompletedTask,
            ct, overlay).ConfigureAwait(false);

        var tail = repair.OutputTailLines > 0 ? result.OutputTail.TakeLast(repair.OutputTailLines).ToArray() : [];
        return result with { OutputTail = tail };
    }
}
