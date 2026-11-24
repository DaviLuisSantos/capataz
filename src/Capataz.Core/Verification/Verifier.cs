using Capataz.Core.Git;
using Capataz.Core.Processes;

namespace Capataz.Core.Verification;

public sealed record VerificationResult(
    bool Passed,
    int ExitCode,
    bool TimedOut,
    bool Cancelled,
    TimeSpan Duration,
    IReadOnlyList<string> OutputTail);

/// <summary>Runs the test command in a fresh, clean worktree checked out at the task commit.</summary>
public sealed class Verifier(WorktreeManager worktrees)
{
    public int TailLines { get; init; } = 40;

    private static readonly Dictionary<string, string?> Environment = new()
    {
        // Persistent MSBuild nodes outlive the command and keep our output pipes open.
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
    };

    public async Task<VerificationResult> VerifyAsync(
        string repo,
        string commit,
        string verifyPath,
        string command,
        TimeSpan timeout,
        Func<OutputLine, ValueTask> onOutput,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(verifyPath))
            await worktrees.RemoveWorktreeAsync(repo, verifyPath, CancellationToken.None).ConfigureAwait(false);
        await worktrees.CreateDetachedWorktreeAsync(repo, verifyPath, commit, cancellationToken).ConfigureAwait(false);
        try
        {
            var tail = new Queue<string>();
            var result = await ProcessRunner.RunAsync(
                Shell.Command(command, verifyPath, Environment),
                line =>
                {
                    tail.Enqueue(line.Text);
                    while (tail.Count > TailLines)
                        tail.Dequeue();
                    return onOutput(line);
                },
                timeout,
                cancellationToken).ConfigureAwait(false);

            var passed = !result.TimedOut && !result.Cancelled && result.ExitCode == 0;
            return new VerificationResult(passed, result.ExitCode, result.TimedOut, result.Cancelled, result.Duration, tail.ToArray());
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(repo, verifyPath, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
