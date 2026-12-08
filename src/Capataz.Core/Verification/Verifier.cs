using Capataz.Core.Config;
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

/// <summary>
/// Runs the test command in a fresh, clean worktree checked out at the task commit, after installing the dependencies
/// it needs (<see cref="DependencyInstall"/>).
/// </summary>
public sealed class Verifier(WorktreeManager worktrees)
{
    public int TailLines { get; init; } = 40;

    /// <summary>
    /// Verifications (build/test commands) running at once across every task, repair and integration; 0 = no limit.
    /// Builds are the heaviest part of a task, so workers can outnumber them. Waiting for a slot does not count
    /// against the command's timeout.
    /// </summary>
    public int MaxConcurrentRuns { get; init; }

    private SemaphoreSlim? _gate;

    private SemaphoreSlim? Gate => MaxConcurrentRuns <= 0
        ? null
        : LazyInitializer.EnsureInitialized(ref _gate, () => new SemaphoreSlim(MaxConcurrentRuns, MaxConcurrentRuns));

    /// <summary>Null = <see cref="DependencyInstall.DefaultRules"/>.</summary>
    public IReadOnlyList<(string Lockfile, string Command)>? InstallRules { get; init; }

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
        var gate = Gate;
        if (gate is null)
            return await VerifyCoreAsync(repo, commit, verifyPath, command, timeout, onOutput, cancellationToken).ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await VerifyCoreAsync(repo, commit, verifyPath, command, timeout, onOutput, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<VerificationResult> VerifyCoreAsync(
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

            void Keep(string text)
            {
                tail.Enqueue(text);
                while (tail.Count > TailLines)
                    tail.Dequeue();
            }

            Task<ProcessResult> RunAsync(string shellCommand, string directory) => ProcessRunner.RunAsync(
                Shell.Command(shellCommand, directory, Environment),
                line =>
                {
                    Keep(line.Text);
                    return onOutput(line);
                },
                timeout,
                cancellationToken);

            var installTime = TimeSpan.Zero;
            RepoConfig? repoConfig = null;
            try { repoConfig = RepoConfig.Load(repo); } catch (InvalidDataException) { }
            if (WorktreeSetup.HasWork(repoConfig, forVerify: true))
            {
                var hook = await WorktreeSetup.RunAsync(
                    repo, verifyPath, repoConfig!.CopyFiles, repoConfig.BeforeVerifyCommand,
                    repoConfig.SetupTimeoutSeconds, ct: cancellationToken).ConfigureAwait(false);
                installTime += TimeSpan.FromMilliseconds(hook.DurationMs);
                if (!hook.Succeeded)
                {
                    Keep($"Worktree setup failed: {hook.Error}");
                    return new VerificationResult(false, 1, false, false, installTime, tail.ToArray());
                }
            }

            foreach (var (directory, install) in DependencyInstall.Plan(verifyPath, command, InstallRules))
            {
                var installed = await RunAsync(install, Path.Combine(verifyPath, directory)).ConfigureAwait(false);
                installTime += installed.Duration;
                if (installed.TimedOut || installed.Cancelled || installed.ExitCode != 0)
                {
                    Keep($"Dependency install failed: `{install}` in '{(directory.Length == 0 ? "." : directory)}'; the tests did not run.");
                    return new VerificationResult(false, installed.ExitCode, installed.TimedOut, installed.Cancelled, installTime, tail.ToArray());
                }
                // The tail reports the test command only.
                tail.Clear();
            }

            var result = await RunAsync(command, verifyPath).ConfigureAwait(false);

            var passed = !result.TimedOut && !result.Cancelled && result.ExitCode == 0;
            return new VerificationResult(passed, result.ExitCode, result.TimedOut, result.Cancelled, installTime + result.Duration, tail.ToArray());
        }
        finally
        {
            await worktrees.RemoveWorktreeAsync(repo, verifyPath, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
