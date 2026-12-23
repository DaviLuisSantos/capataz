using Capataz.Core.Git;
using Capataz.Core.Processes;

namespace Capataz.Core.Verification;

/// <summary>One lockfile sync run: <paramref name="Directory"/> is relative to the worktree root ("" = root).</summary>
public sealed record DependencySyncRun(
    string Directory,
    string Command,
    int ExitCode,
    bool TimedOut,
    long DurationMs,
    IReadOnlyList<string> OutputTail)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>
/// Result of <see cref="DependencySync.SyncAndCommitAsync"/>: the commit to verify (the worker's, or the sync commit on top
/// of it), and the files the sync commit itself changed (the test guard never flags them).
/// </summary>
public sealed record DependencySyncOutcome(CommitInfo Commit, IReadOnlyList<DependencySyncRun> Runs, IReadOnlyList<string>? SyncedFiles = null);

/// <summary>
/// Regenerates lockfiles after a worker changed a manifest (see <see cref="DependencySyncOptions"/>), in the worker's
/// worktree, and commits them on top of the worker's commit.
/// </summary>
public sealed class DependencySync(DependencySyncOptions options, WorktreeManager worktrees)
{
    private const int TailLines = 30;

    /// <summary>Folders (relative, '/'-separated) and the command to run in each, for the given changed files.</summary>
    public IReadOnlyList<(string Directory, string Command)> Plan(string worktree, IEnumerable<string> changedFiles)
    {
        if (!options.Enabled)
            return [];
        var result = new List<(string, string)>();
        foreach (var file in changedFiles.Select(f => f.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var slash = file.LastIndexOf('/');
            var name = slash < 0 ? file : file[(slash + 1)..];
            var dir = slash < 0 ? "" : file[..slash];
            foreach (var rule in options.EffectiveRules)
            {
                if (string.IsNullOrWhiteSpace(rule.Command)
                    || !string.Equals(name, rule.Manifest, StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(Path.Combine(worktree, dir, rule.Lockfile)))
                    continue;
                if (!result.Contains((dir, rule.Command)))
                    result.Add((dir, rule.Command));
            }
        }
        return result;
    }

    /// <summary>
    /// Runs the sync for every changed manifest and commits what changed. A failed sync is reported, not thrown:
    /// verification then fails with the real error and the repair sees it.
    /// </summary>
    public async Task<DependencySyncOutcome> SyncAndCommitAsync(
        string worktree, CommitInfo workerCommit, Func<OutputLine, ValueTask>? onOutput, CancellationToken ct)
    {
        var plan = Plan(worktree, workerCommit.Files);
        if (plan.Count == 0)
            return new DependencySyncOutcome(workerCommit, []);

        var runs = new List<DependencySyncRun>();
        foreach (var (dir, command) in plan)
        {
            // The package manager writes in node_modules: linked packages become copies first, or it would write in the repository's.
            var modules = Path.Combine(worktree, dir, "node_modules");
            try
            {
                if (DirectoryLinks.LinkedSource(modules, worktree) is { } source)
                    DirectoryLinks.Materialize(source, modules);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                runs.Add(new DependencySyncRun(dir, command, -1, false, 0, [ex.Message]));
                continue;
            }

            var tail = new Queue<string>();
            var result = await ProcessRunner.RunAsync(
                Shell.Command(command, Path.Combine(worktree, dir), ToolEnvironment.Clean),
                line =>
                {
                    tail.Enqueue(line.Text);
                    while (tail.Count > TailLines)
                        tail.Dequeue();
                    return onOutput?.Invoke(line) ?? ValueTask.CompletedTask;
                },
                TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)),
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            runs.Add(new DependencySyncRun(dir, command, result.ExitCode, result.TimedOut, (long)result.Duration.TotalMilliseconds, tail.ToArray()));
        }

        var synced = await worktrees.CommitAllAsync(worktree, "capataz: sync lockfiles", ct).ConfigureAwait(false);
        if (synced is null)
            return new DependencySyncOutcome(workerCommit, runs);
        var files = workerCommit.Files.Union(synced.Files, StringComparer.OrdinalIgnoreCase).ToList();
        return new DependencySyncOutcome(new CommitInfo(synced.Commit, files), runs, synced.Files);
    }
}
