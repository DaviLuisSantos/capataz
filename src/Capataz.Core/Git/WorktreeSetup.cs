using Capataz.Core.Config;
using Capataz.Core.Processes;

namespace Capataz.Core.Git;

/// <summary>Applies declarative <c>.capataz.json</c> file copies and setup commands inside a worktree.</summary>
public static class WorktreeSetup
{
    public const int DefaultTimeoutSeconds = 120;

    public sealed record Outcome(
        IReadOnlyList<string> CopiedFiles,
        string? Command,
        bool Succeeded,
        long DurationMs,
        string? Error = null,
        IReadOnlyList<DirectoryCloneStats>? Directories = null);

    public static async Task<Outcome> RunAsync(
        string repoRoot,
        string worktreePath,
        IReadOnlyList<string>? copyFiles,
        string? command,
        int? timeoutSeconds,
        TimeProvider? time = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? copyDirectories = null)
    {
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var copied = new List<string>();
        IReadOnlyList<DirectoryCloneStats>? dirs = null;

        if (copyFiles is { Count: > 0 })
        {
            try
            {
                copied.AddRange(CopyFiles(repoRoot, worktreePath, copyFiles));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new Outcome(copied, command, false, Elapsed(clock, started), ex.Message);
            }
        }

        if (copyDirectories is { Count: > 0 })
        {
            try
            {
                dirs = CopyDirectories(repoRoot, worktreePath, copyDirectories, clock);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new Outcome(copied, command, false, Elapsed(clock, started), ex.Message);
            }
        }

        if (string.IsNullOrWhiteSpace(command))
            return new Outcome(copied, null, true, Elapsed(clock, started), null, dirs);

        var timeout = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds ?? DefaultTimeoutSeconds));
        var tail = new Queue<string>();
        var result = await ProcessRunner.RunAsync(
            Shell.Command(command, worktreePath, ToolEnvironment.Clean),
            line =>
            {
                tail.Enqueue(line.Text);
                while (tail.Count > 20)
                    tail.Dequeue();
                return ValueTask.CompletedTask;
            },
            timeout,
            ct).ConfigureAwait(false);

        if (result.TimedOut)
            return new Outcome(copied, command, false, Elapsed(clock, started), $"timed out after {(int)timeout.TotalSeconds}s");
        if (result.Cancelled)
            return new Outcome(copied, command, false, Elapsed(clock, started), "cancelled");
        if (result.ExitCode != 0)
        {
            var err = tail.Count > 0 ? string.Join(" | ", tail) : $"exit code {result.ExitCode}";
            return new Outcome(copied, command, false, Elapsed(clock, started), err);
        }

        return new Outcome(copied, command, true, Elapsed(clock, started), null, dirs);
    }

    /// <summary>
    /// Carries existing relative directories (node_modules, bin, obj...) from the main checkout into the worktree,
    /// cloning copy-on-write where the filesystem allows and copying otherwise. Same path rules as <see cref="CopyFiles"/>.
    /// </summary>
    public static IReadOnlyList<DirectoryCloneStats> CopyDirectories(
        string repoRoot, string worktreePath, IReadOnlyList<string> directories, TimeProvider? time = null)
    {
        var results = new List<DirectoryCloneStats>();
        foreach (var (rel, src, dst) in ResolveDirectories(repoRoot, worktreePath, directories))
        {
            if (!Directory.Exists(src))
                continue;
            // A copy left by a removed worktree may have been changed there: it is brought back in line with the source.
            if (DependencyShelf.TryTake(src, worktreePath, dst))
            {
                try
                {
                    results.Add(CowCloner.CloneDirectory(src, dst, rel, time, mirror: true));
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A read-only or open file in the way: start over with a fresh copy.
                    WorktreeManager.DeleteDirectoryAsync(dst).GetAwaiter().GetResult();
                }
            }
            results.Add(CowCloner.CloneDirectory(src, dst, rel, time));
        }

        return results;
    }

    /// <summary>The relative path, source and destination of each directory, refusing paths outside either root.</summary>
    internal static IReadOnlyList<(string Relative, string Source, string Destination)> ResolveDirectories(
        string repoRoot, string worktreePath, IReadOnlyList<string> directories)
    {
        var repoFull = WithTrailingSeparator(Path.GetFullPath(repoRoot));
        var workFull = WithTrailingSeparator(Path.GetFullPath(worktreePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var results = new List<(string, string, string)>();

        foreach (var raw in directories)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var rel = raw.Trim();
            if (Path.IsPathRooted(rel) || rel.StartsWith('/') || rel.StartsWith('\\'))
                throw new InvalidOperationException($"CopyDirectories path must be relative: '{raw}'.");
            var segments = rel.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments.Any(s => s == ".."))
                throw new InvalidOperationException($"CopyDirectories path escapes repository root: '{raw}'.");

            var src = Path.GetFullPath(Path.Combine(repoFull, rel));
            var dst = Path.GetFullPath(Path.Combine(workFull, rel));
            if (!src.StartsWith(repoFull, comparison) || !dst.StartsWith(workFull, comparison))
                throw new InvalidOperationException($"CopyDirectories path escapes repository boundary: '{raw}'.");

            results.Add((rel.Replace('\\', '/'), src, dst));
        }

        return results;
    }

    /// <summary>
    /// Safely copies existing relative paths from <paramref name="repoRoot"/> into <paramref name="worktreePath"/>.
    /// Rejects absolute paths or any traversal outside either directory.
    /// </summary>
    public static IReadOnlyList<string> CopyFiles(string repoRoot, string worktreePath, IReadOnlyList<string> files)
    {
        var repoFull = WithTrailingSeparator(Path.GetFullPath(repoRoot));
        var workFull = WithTrailingSeparator(Path.GetFullPath(worktreePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var copied = new List<string>();

        foreach (var raw in files)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var rel = raw.Trim();
            if (Path.IsPathRooted(rel) || rel.StartsWith('/') || rel.StartsWith('\\'))
                throw new InvalidOperationException($"CopyFiles path must be relative: '{raw}'.");

            var segments = rel.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s == ".."))
                throw new InvalidOperationException($"CopyFiles path escapes repository root: '{raw}'.");

            var src = Path.GetFullPath(Path.Combine(repoFull, rel));
            var dst = Path.GetFullPath(Path.Combine(workFull, rel));
            if (!src.StartsWith(repoFull, comparison) || !dst.StartsWith(workFull, comparison))
                throw new InvalidOperationException($"CopyFiles path escapes repository boundary: '{raw}'.");

            if (!File.Exists(src))
                continue;

            var dstDir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);
            File.Copy(src, dst, overwrite: true);
            copied.Add(rel.Replace('\\', '/'));
        }

        return copied;
    }

    public static bool HasWork(RepoConfig? config, bool forVerify) =>
        config is not null
        && (config.CopyFiles is { Count: > 0 }
            || config.CopyDirectories is { Count: > 0 }
            || !string.IsNullOrWhiteSpace(forVerify ? config.BeforeVerifyCommand : config.SetupCommand));

    private static string WithTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static long Elapsed(TimeProvider clock, long started) =>
        (long)clock.GetElapsedTime(started).TotalMilliseconds;
}
