using Capataz.Core.Config;
using Capataz.Core.Processes;

namespace Capataz.Core.Git;

/// <summary>Applies declarative <c>.capataz.json</c> file copies and setup commands inside a worktree.</summary>
public static class WorktreeSetup
{
    public const int DefaultTimeoutSeconds = 120;

    /// <summary>A task that declares one of these is going to change the packages: its folders are copies, not links.</summary>
    private static readonly string[] PackageFiles =
    [
        "package.json", "package-lock.json", "npm-shrinkwrap.json", "pnpm-lock.yaml", "pnpm-workspace.yaml", "yarn.lock",
        "bun.lock", "bun.lockb",
    ];

    public sealed record Outcome(
        IReadOnlyList<string> CopiedFiles,
        string? Command,
        bool Succeeded,
        long DurationMs,
        string? Error = null,
        IReadOnlyList<DirectoryCloneStats>? Directories = null,
        bool DiskFull = false);

    /// <summary>There was no room left on the disk: nothing the worker could fix.</summary>
    internal static bool IsDiskFull(Exception ex) => ex switch
    {
        AggregateException many => many.InnerExceptions.Any(IsDiskFull),
        // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL and ENOSPC.
        IOException io => (io.HResult & 0xFFFF) is 112 or 39 || (!OperatingSystem.IsWindows() && io.HResult == 28),
        _ => ex.InnerException is { } inner && IsDiskFull(inner),
    };

    /// <param name="linkDirectories">Folders whose packages may be linked; null = the repository's <c>.capataz.json</c>.</param>
    /// <param name="link">
    /// Only for the worktree of a task: <paramref name="linkDirectories"/> and the <c>node_modules</c> of
    /// <paramref name="copyDirectories"/> (without a <paramref name="command"/>) may get junctions
    /// (<see cref="DirectoryLinks"/>). Otherwise all are copied.
    /// </param>
    /// <param name="declaredFiles">The files the task says it changes.</param>
    public static async Task<Outcome> RunAsync(
        string repoRoot,
        string worktreePath,
        IReadOnlyList<string>? copyFiles,
        string? command,
        int? timeoutSeconds,
        TimeProvider? time = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? copyDirectories = null,
        IReadOnlyList<string>? linkDirectories = null,
        bool link = false,
        IReadOnlyList<string>? declaredFiles = null)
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
                return new Outcome(copied, command, false, Elapsed(clock, started), ex.Message, DiskFull: IsDiskFull(ex));
            }
        }

        linkDirectories ??= ConfiguredLinks(repoRoot);
        string[] directories = [.. copyDirectories ?? [], .. linkDirectories];
        if (directories.Length > 0)
        {
            try
            {
                // A setup command may write inside a package (npm rebuild): only the folders the repository asked to link are.
                var automatic = string.IsNullOrWhiteSpace(command) ? copyDirectories ?? [] : [];
                var linkable = link && !ChangesPackages(declaredFiles)
                    ? await LinkableAsync(repoRoot, worktreePath, automatic, linkDirectories, ct).ConfigureAwait(false)
                    : null;
                dirs = CopyDirectories(repoRoot, worktreePath, directories, clock, linkable);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new Outcome(copied, command, false, Elapsed(clock, started), ex.Message, DiskFull: IsDiskFull(ex));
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
    /// <param name="linkable">Destinations (full paths) whose packages are linked instead, when that can be done.</param>
    public static IReadOnlyList<DirectoryCloneStats> CopyDirectories(
        string repoRoot, string worktreePath, IReadOnlyList<string> directories, TimeProvider? time = null,
        IReadOnlySet<string>? linkable = null)
    {
        var clock = time ?? TimeProvider.System;
        var results = new List<DirectoryCloneStats>();
        // The same folder twice would copy over the links of the first time.
        var resolved = ResolveDirectories(repoRoot, worktreePath, directories)
            .DistinctBy(d => Path.TrimEndingDirectorySeparator(d.Destination), PathComparer);
        foreach (var (rel, src, dst) in resolved)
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
            var started = clock.GetTimestamp();
            if (linkable?.Contains(Path.TrimEndingDirectorySeparator(dst)) == true
                && DirectoryLinks.TryLinkPackages(src, dst, out var linked))
            {
                results.Add(new DirectoryCloneStats(rel, "link", 0, 0, 0, Elapsed(clock, started), Linked: linked));
                continue;
            }
            results.Add(CowCloner.CloneDirectory(src, dst, rel, time));
        }

        return results;
    }

    /// <summary>
    /// The destinations that may be linked: those of <paramref name="linkDirectories"/>, and the <c>node_modules</c> of
    /// <paramref name="copyDirectories"/> where no copy-on-write clone is possible. Only folders git ignores: it goes through
    /// a junction, and <c>add -A</c> would take the packages.
    /// </summary>
    private static async Task<IReadOnlySet<string>> LinkableAsync(
        string repoRoot, string worktreePath, IReadOnlyList<string> copyDirectories, IReadOnlyList<string> linkDirectories,
        CancellationToken ct)
    {
        var candidates = ResolveDirectories(repoRoot, worktreePath, linkDirectories)
            .Concat(ResolveDirectories(repoRoot, worktreePath, copyDirectories).Where(d =>
                string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(d.Destination)), "node_modules", StringComparison.OrdinalIgnoreCase)
                && !CowCloner.CanTryClone(d.Source, d.Destination)));

        var git = new GitClient();
        var linkable = new HashSet<string>(PathComparer);
        foreach (var (rel, src, dst) in candidates)
        {
            if (!Directory.Exists(src) || File.Exists(dst))
                continue;
            // A rule such as "node_modules/" only matches what is a folder on disk.
            var missing = !Directory.Exists(dst);
            if (missing)
                Directory.CreateDirectory(dst);
            var ignored = await git.RunAsync(worktreePath, ["check-ignore", "-q", "--", rel.TrimEnd('/')], ct).ConfigureAwait(false);
            if (missing)
                Directory.Delete(dst);
            if (ignored.Success)
                linkable.Add(Path.TrimEndingDirectorySeparator(dst));
        }

        return linkable;
    }

    private static bool ChangesPackages(IReadOnlyList<string>? files) =>
        files?.Any(f => PackageFiles.Contains(Path.GetFileName(f.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase)) == true;

    private static IReadOnlyList<string> ConfiguredLinks(string repoRoot)
    {
        try
        {
            return RepoConfig.Load(repoRoot)?.LinkDirectories ?? [];
        }
        catch (InvalidDataException)
        {
            return [];
        }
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
            || config.LinkDirectories is { Count: > 0 }
            || !string.IsNullOrWhiteSpace(forVerify ? config.BeforeVerifyCommand : config.SetupCommand));

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string WithTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static long Elapsed(TimeProvider clock, long started) =>
        (long)clock.GetElapsedTime(started).TotalMilliseconds;
}
