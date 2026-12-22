using System.Text;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Processes;
using Capataz.Core.Verification;

namespace Capataz.Core.Jobs;

/// <summary>Runs a stage with <see cref="Verifier"/>, in a clean worktree of the commit.</summary>
public sealed class VerifierStageRunner(Verifier verifier, WorktreeManager worktrees, DataPaths paths) : IStageRunner
{
    private const string OutputMarker = "capataz-stage-output";

    private readonly GitClient _git = new();

    public async Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
        Func<string, CancellationToken, Task>? afterRun, CancellationToken ct)
    {
        // Parsed output must not start with what the dependency install printed, so the command marks where its own begins.
        var command = stage.Parse == "findings-json" ? $"echo {OutputMarker}&& {stage.Command}" : stage.Command;
        var id = string.Concat(stage.Id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        // Its own folder per run: jobs running the same stage at once must not remove each other's worktree.
        var verifyPath = paths.VerifyWorktree($"stage-{id}-{Guid.NewGuid().ToString("N")[..8]}");

        var stdout = new StringBuilder();
        var result = await verifier.VerifyAsync(repo, commit, verifyPath, command, timeout,
            line =>
            {
                if (line.Stream == OutputStream.StdOut)
                {
                    lock (stdout)
                    {
                        if (IsMarker(line.Text))
                            stdout.Clear();
                        else
                            stdout.Append(line.Text).Append('\n');
                    }
                }
                return ValueTask.CompletedTask;
            },
            ct, afterRun: afterRun).ConfigureAwait(false);

        lock (stdout)
            return new StageRun(result.Passed, result.ExitCode, result.TimedOut, result.Cancelled, result.Duration, stdout.ToString(),
                result.OutputTail.Where(l => !IsMarker(l)).ToArray());
    }

    public async Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct)
    {
        var relative = path.Replace('\\', '/');
        if (relative.Length == 0 || relative.StartsWith('/') || relative.Contains(':') || relative.Split('/').Contains(".."))
            return null;

        // The worktree manager only reads whole repositories; a file of a commit is asked to git directly.
        var shown = await _git.RunAsync(repo, ["show", $"{commit}:{relative}"], ct).ConfigureAwait(false);
        if (shown.Success)
            return shown.StdOut;
        if (shown.StdErr.Contains("does not exist in", StringComparison.Ordinal)
            || shown.StdErr.Contains("exists on disk, but not in", StringComparison.Ordinal))
            return null;
        throw new GitException($"git show {commit}:{relative} failed ({shown.ExitCode}): {shown.StdErr.Trim()}");
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct) =>
        (await _git.RunCheckedAsync(repo, ["ls-tree", "-r", "-z", "--name-only", commit], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool IsMarker(string line) => line.Trim() == OutputMarker;
}
