using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Runs the job's test command against the integration commit, in a clean worktree, with a timeout.</summary>
public sealed class JobVerifier(Verifier verifier, IEventStore store, IOptions<CapatazOptions> options, DataPaths paths)
{
    /// <param name="overlay">Existing tests to bring back from the base before the command runs (see <see cref="TestGuard"/>).</param>
    public async Task<VerificationResult> VerifyAsync(
        string jobId, string repoPath, string commit, string testCommand, CancellationToken ct, TestOverlay? overlay = null)
    {
        var repair = options.Value.Repair;
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(testCommand, commit), scope, CancellationToken.None)
            .ConfigureAwait(false);

        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}");
        var result = await verifier.VerifyAsync(
            repoPath, commit, verifyPath, testCommand,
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
    public async Task<VerificationResult> VerifyQuietAsync(
        string jobId, string repoPath, string commit, string command, string slot, CancellationToken ct, TestOverlay? overlay = null)
    {
        var repair = options.Value.Repair;
        var verifyPath = paths.VerifyWorktree($"job-{jobId[^Math.Min(8, jobId.Length)..]}-{slot}");
        var result = await verifier.VerifyAsync(
            repoPath, commit, verifyPath, command,
            TimeSpan.FromSeconds(repair.JobVerifyTimeoutSeconds),
            _ => ValueTask.CompletedTask,
            ct, overlay).ConfigureAwait(false);

        var tail = repair.OutputTailLines > 0 ? result.OutputTail.TakeLast(repair.OutputTailLines).ToArray() : [];
        return result with { OutputTail = tail };
    }
}
