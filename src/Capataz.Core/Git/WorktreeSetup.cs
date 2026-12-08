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
        string? Error = null);

    public static async Task<Outcome> RunAsync(
        string repoRoot,
        string worktreePath,
        IReadOnlyList<string>? copyFiles,
        string? command,
        int? timeoutSeconds,
        TimeProvider? time = null,
        CancellationToken ct = default)
    {
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var copied = new List<string>();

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

        if (string.IsNullOrWhiteSpace(command))
            return new Outcome(copied, null, true, Elapsed(clock, started));

        var timeout = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds ?? DefaultTimeoutSeconds));
        var tail = new Queue<string>();
        var result = await ProcessRunner.RunAsync(
            Shell.Command(command, worktreePath),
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

        return new Outcome(copied, command, true, Elapsed(clock, started));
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
            || !string.IsNullOrWhiteSpace(forVerify ? config.BeforeVerifyCommand : config.SetupCommand));

    private static string WithTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static long Elapsed(TimeProvider clock, long started) =>
        (long)clock.GetElapsedTime(started).TotalMilliseconds;
}
