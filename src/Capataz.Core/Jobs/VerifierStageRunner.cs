using System.Globalization;
using System.Text;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Processes;
using Capataz.Core.Verification;
using Capataz.Core.Workspaces;

namespace Capataz.Core.Jobs;

/// <summary>Runs a stage with <see cref="Verifier"/>, in a clean worktree of the commit.</summary>
public sealed class VerifierStageRunner(Verifier verifier, WorktreeManager worktrees, DataPaths paths) : IStageRunner
{
    private const string OutputMarker = "capataz-stage-output";

    private const long MaxTextFileBytes = 512 * 1024, MaxTextBytes = 4 * 1024 * 1024;
    private const int MaxPathChars = 24_000;

    // What the workspace does not take as an attachment, and lock files: their size must not count as text left out.
    private static readonly HashSet<string> NoText = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ico", ".bmp", ".tif", ".tiff", ".avif", ".psd", ".ai", ".eps", ".woff", ".eot", ".zip", ".gz", ".7z", ".rar", ".tar", ".jar",
        ".exe", ".dll", ".so", ".bin", ".db", ".sqlite", ".mov", ".avi", ".mkv", ".flac", ".lock", ".map",
    };

    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp",
    };

    private readonly GitClient _git = new();

    /// <summary>Whether the file is a document whose text only a worker can read.</summary>
    internal static bool IsDocument(string path) => Documents.Contains(Path.GetExtension(path));

    public async Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
        Func<string, CancellationToken, Task>? afterRun, CancellationToken ct)
    {
        // Parsed output must not start with what the dependency install printed, so the command marks where its own begins.
        var command = stage.ReportsJson ? Marked(stage.Command) : stage.Command;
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

    public Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct) =>
        worktrees.ListFilesAsync(repo, commit, ct);

    public async Task<IReadOnlyList<string>> ChangedFilesAsync(string repo, string from, string to, CancellationToken ct) =>
        (await _git.RunCheckedAsync(repo, ["diff", "--name-only", "-z", "--no-renames", "--diff-filter=d", from, to], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    public async Task<JobChanges> JobChangesAsync(JobCreated job, string commit, CancellationToken ct)
    {
        var since = new List<string>();
        var files = (await ListFilesAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        foreach (var branch in new[] { job.BaseRef, "HEAD" }.Distinct(StringComparer.Ordinal))
        {
            var shared = await _git.RunAsync(job.RepoPath, ["merge-base", branch, commit], ct).ConfigureAwait(false);
            // A branch that already has the commit has the work of the job too, and tells nothing apart.
            if (shared.Success && shared.StdOut.Trim() is { Length: > 0 } common && common != job.BaseCommit
                && common != await worktrees.ResolveCommitAsync(job.RepoPath, commit, ct).ConfigureAwait(false))
            {
                files.UnionWith(await ListFilesAsync(job.RepoPath, common, ct).ConfigureAwait(false));
                if (await worktrees.IsAncestorAsync(job.RepoPath, job.BaseCommit, common, ct).ConfigureAwait(false))
                    since.Add(common);
            }
        }

        // Against the user's own version, what they changed themselves is no change; with two, one is enough.
        if (since.Count == 0)
            since.Add(job.BaseCommit);
        IEnumerable<string>? changed = null, deleted = null;
        foreach (var from in since)
        {
            var now = await ChangedFilesAsync(job.RepoPath, from, commit, ct).ConfigureAwait(false);
            var gone = (await _git.RunCheckedAsync(job.RepoPath, ["diff", "--name-only", "-z", "--no-renames", "--diff-filter=D", from, commit], ct)
                .ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            changed = changed?.Intersect(now) ?? now;
            deleted = deleted?.Intersect(gone) ?? gone;
        }
        return new JobChanges([.. changed!], [.. deleted!], [.. files]);
    }

    public IReadOnlyList<string> LeftBySetup(string jobId) => worktrees.LeftBySetup(JobIntegrator.BranchPrefix(jobId));

    public async Task ExportAsync(string repo, string commit, IReadOnlyList<string> files, string folder, CancellationToken ct)
    {
        using var index = new TemporaryIndex(_git, repo);
        await index.RunAsync(["read-tree", commit], ct).ConfigureAwait(false);
        foreach (var chunk in files.Chunk(100))
            await index.RunAsync(["checkout-index", "-f", $"--prefix={folder.Replace('\\', '/').TrimEnd('/')}/", "--", .. chunk], ct)
                .ConfigureAwait(false);
    }

    /// <summary>Files up to <see cref="MaxTextFileBytes"/> and <see cref="MaxTextBytes"/> in all, the smallest first.</summary>
    public async Task<CommitText> ReadTextsAsync(string repo, string commit, CancellationToken ct)
    {
        // "<mode> blob <object> <size>\t<path>"
        var tree = await _git.RunCheckedAsync(repo, ["ls-tree", "-r", "-l", "-z", commit], ct).ConfigureAwait(false);
        var entries = tree.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split('\t', 2))
            .Where(entry => entry.Length == 2)
            .ToLookup(entry => IsDocument(entry[1]));
        var files = entries[false]
            .Where(entry => !NoText.Contains(Path.GetExtension(entry[1])) && !WorkspaceFileStore.IsBinaryName(entry[1]))
            .Select(entry => (Path: entry[1], Fields: entry[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Where(file => file.Fields is [_, "blob", _, _])
            .Select(file => (file.Path, Size: long.Parse(file.Fields[3], CultureInfo.InvariantCulture)))
            .OrderBy(file => file.Size)
            .ToList();

        long total = 0;
        var wanted = files.TakeWhile(file => file.Size <= MaxTextFileBytes && (total += file.Size) <= MaxTextBytes).Select(f => f.Path).ToList();
        var text = new StringBuilder();
        for (var next = 0; next < wanted.Count;)
        {
            // One grep that matches every line gives many files at once, and skips the binary ones; its command line has a limit.
            var batch = new List<string>();
            for (var length = 0; next < wanted.Count && (batch.Count == 0 || length + wanted[next].Length < MaxPathChars); next++)
            {
                batch.Add(wanted[next]);
                length += wanted[next].Length + 3;
            }
            var found = await _git.RunAsync(repo,
                ["--literal-pathspecs", "grep", "-I", "-h", "--no-color", "--no-line-number", "--no-column", "-e", "", commit, "--", .. batch], ct)
                .ConfigureAwait(false);
            // 1 = no line in any of them.
            if (found.ExitCode > 1)
                throw new GitException($"git grep {commit} failed ({found.ExitCode}): {found.StdErr.Trim()}");
            text.Append(found.StdOut);
        }
        return new CommitText(text.ToString(), files.Count - wanted.Count, entries[true].Count());
    }

    /// <summary>The command, after a line that tells its output from what the dependency install printed.</summary>
    internal static string Marked(string command) => $"echo {OutputMarker}&& {command}";

    internal static bool IsMarker(string line) => line.Trim() == OutputMarker;
}
