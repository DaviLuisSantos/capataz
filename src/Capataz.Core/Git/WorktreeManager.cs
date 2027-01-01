using System.Collections.Concurrent;
using System.Diagnostics;
using Capataz.Core.Processes;

namespace Capataz.Core.Git;

public sealed record CommitInfo(string Commit, IReadOnlyList<string> Files);

/// <summary>A file of the index: its mode and the object with its content.</summary>
public sealed record StagedFile(string Path, string Mode, string Object);

public sealed record MergeResult(bool Succeeded, string? HeadCommit, string? ConflictBranch, IReadOnlyList<string> ConflictFiles);

/// <summary>Creates, commits in and removes git worktrees for tasks.</summary>
public sealed class WorktreeManager(GitClient git, WorktreeReaper reaper)
{
    // Commits made by Capataz carry the identity of the repository's owner and never wait on a signing prompt.
    private async Task<string[]> CommitConfigAsync(string worktree, CancellationToken ct) =>
        [.. (await GitIdentity.ResolveAsync(git, worktree, ct).ConfigureAwait(false)).Config, "-c", "commit.gpgsign=false"];

    /// <summary>
    /// Resolved path of the <c>mergiraf</c> executable used as a structural merge driver; null leaves git's own merge alone.
    /// See <see cref="ResolveMergiraf"/>.
    /// </summary>
    public string? Mergiraf { get; init; }

    private const string MergirafAttributes =
        "*.cs merge=mergiraf\n*.ts merge=mergiraf\n*.tsx merge=mergiraf\n*.js merge=mergiraf\n*.json merge=mergiraf\n" +
        "*.py merge=mergiraf\n*.go merge=mergiraf\n*.rs merge=mergiraf\n*.yaml merge=mergiraf\n*.yml merge=mergiraf\n";

    /// <summary>
    /// Turns the <c>Mergiraf</c> option into an executable path: null/empty = off, "auto" = <c>mergiraf</c> on PATH,
    /// anything else is taken as the path. Null when it is off or the executable is not found.
    /// </summary>
    public static string? ResolveMergiraf(string? option)
    {
        if (string.IsNullOrWhiteSpace(option))
            return null;
        var value = option.Trim();
        return ExecutableResolver.Resolve(string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase) ? "mergiraf" : value);
    }

    /// <summary>
    /// The <c>-c</c> arguments that enable the Mergiraf merge driver for one git call (empty when <see cref="Mergiraf"/> is
    /// not set). The attributes file lives in the Capataz temp folder: <c>.git/info/attributes</c> is shared with the
    /// user's repository and is never written.
    /// </summary>
    public IReadOnlyList<string> MergeDriverConfig()
    {
        if (string.IsNullOrWhiteSpace(Mergiraf))
            return [];
        var exe = Mergiraf.Replace('\\', '/');
        var attributes = EnsureMergirafAttributesFile();
        if (attributes is null)
            return [];
        return
        [
            "-c", "merge.mergiraf.name=mergiraf",
            "-c", $"merge.mergiraf.driver=\"{exe}\" merge --git %O %A %B -s %S -x %X -y %Y -p %P",
            "-c", $"core.attributesFile={attributes}",
        ];
    }

    private static string? EnsureMergirafAttributesFile()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "capataz");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "mergiraf-attributes");
            if (!File.Exists(file) || File.ReadAllText(file) != MergirafAttributes)
            {
                var tmp = $"{file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, MergirafAttributes);
                File.Move(tmp, file, overwrite: true);
            }
            return file.Replace('\\', '/');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the attributes file the driver would never be picked: plain git merge.
            return null;
        }
    }

    /// <summary>Returns the repository top-level directory, or null if <paramref name="path"/> is not inside a git work tree.</summary>
    public async Task<string?> GetRepositoryRootAsync(string path, CancellationToken ct = default)
    {
        if (!Directory.Exists(path))
            return null;
        var r = await git.RunAsync(path, ["rev-parse", "--is-inside-work-tree", "--show-toplevel"], ct).ConfigureAwait(false);
        if (!r.Success)
            return null;
        var lines = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2 || lines[0] != "true")
            return null;
        return Processes.RealPath.Resolve(lines[1]);
    }

    public async Task<string?> ResolveCommitAsync(string repo, string revision, CancellationToken ct = default)
    {
        var r = await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", revision + "^{commit}"], ct).ConfigureAwait(false);
        return r.Success ? r.StdOut.Trim() : null;
    }

    /// <summary>Creates <paramref name="branch"/> at <paramref name="commit"/>, in a new worktree. Fails when it exists somewhere else.</summary>
    public async Task CreateBranchWorktreeAsync(string repo, string path, string branch, string commit, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (JobRefs.IsInternal(branch))
        {
            var start = await ResolveCommitAsync(repo, commit, ct).ConfigureAwait(false) ?? throw new GitException($"'{commit}' is not a commit.");
            var found = await LocateAsync(repo, branch, ct).ConfigureAwait(false);
            if (found is null)
                // The empty old value: only if nobody created it meanwhile.
                await git.RunCheckedAsync(repo, ["update-ref", JobRefs.Of(branch), start, ""], ct).ConfigureAwait(false);
            else if (found.Tip != start)
                throw new GitException($"'{branch}' already exists.");
            await AddOnRefAsync(repo, path, branch, found ?? new Located(JobRefs.Of(branch), start), ct).ConfigureAwait(false);
            return;
        }
        var first = await RunAddAsync(repo, path, ["worktree", "add", "-b", branch, path, commit], check: false, ct).ConfigureAwait(false);
        if (first.Success)
            return;
        // A failed add (a git lock taken by a parallel add, say) may have created the branch before it failed: the
        // retry then checks that branch out instead of failing on "a branch named ... already exists".
        await PruneWorktreesAsync(repo, ct).ConfigureAwait(false);
        var tip = await ResolveCommitAsync(repo, branch, ct).ConfigureAwait(false);
        var retry = tip is not null && string.Equals(tip, await ResolveCommitAsync(repo, commit, ct).ConfigureAwait(false), StringComparison.Ordinal)
            ? new[] { "worktree", "add", path, branch }
            : new[] { "worktree", "add", "-b", branch, path, commit };
        await RunAddAsync(repo, path, retry, check: true, ct).ConfigureAwait(false);
    }

    public async Task CreateDetachedWorktreeAsync(string repo, string path, string commit, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AddWorktreeAsync(repo, path, ["worktree", "add", "--detach", path, commit], ct).ConfigureAwait(false);
    }

    /// <summary>Checks out an existing branch into a new worktree.</summary>
    public async Task CreateWorktreeOnBranchAsync(string repo, string path, string branch, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (JobRefs.IsInternal(branch) && await LocateAsync(repo, branch, ct).ConfigureAwait(false) is { } found)
            await AddOnRefAsync(repo, path, branch, found, ct).ConfigureAwait(false);
        else
            await AddWorktreeAsync(repo, path, ["worktree", "add", path, branch], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The worktree of a job stands on a detached HEAD, and its registration names the ref that keeps its commits
    /// (<see cref="SaveHeadAsync"/>). A job of an earlier version has a branch, which is checked out as before.
    /// </summary>
    private async Task AddOnRefAsync(string repo, string path, string branch, Located at, CancellationToken ct)
    {
        if (at.Ref != JobRefs.Of(branch))
        {
            await AddWorktreeAsync(repo, path, ["worktree", "add", path, branch], ct).ConfigureAwait(false);
            return;
        }
        await AddWorktreeAsync(repo, path, ["worktree", "add", "--detach", path, at.Tip], ct).ConfigureAwait(false);
        var admin = FindAdminDirectory(path) ?? throw new GitException($"The worktree {path} has no registration.");
        await WriteFollowedAsync(admin, at).ConfigureAwait(false);
    }

    /// <summary>A ref and the commit it is at.</summary>
    private sealed record Located(string Ref, string Tip);

    /// <summary>Where a branch is: for one of a job, its internal ref or, from an earlier version, a branch. Null when it does not exist.</summary>
    private async Task<Located?> LocateAsync(string repo, string branch, CancellationToken ct)
    {
        string[] refs = JobRefs.IsInternal(branch) ? [JobRefs.Of(branch), JobRefs.Head(branch)] : [JobRefs.Head(branch)];
        var listed = (await git.RunCheckedAsync(repo, ["for-each-ref", "--format=%(objectname) %(refname)", .. refs], ct).ConfigureAwait(false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2)).ToDictionary(l => l[1], l => l[0], StringComparer.Ordinal);
        return refs.Where(listed.ContainsKey).Select(r => new Located(r, listed[r])).FirstOrDefault();
    }

    /// <summary>The ref to write for a branch: the one it has, else the one it would be created with.</summary>
    private async Task<string> RefAsync(string repo, string branch, CancellationToken ct) =>
        !JobRefs.IsInternal(branch) ? JobRefs.Head(branch)
        : (await LocateAsync(repo, branch, ct).ConfigureAwait(false))?.Ref ?? JobRefs.Of(branch);

    /// <summary>In the registration of a worktree: the ref that keeps its commits and, in the second line, where it was left.</summary>
    private const string FollowedFile = "capataz-ref";

    private static Task WriteFollowedAsync(string admin, Located at) =>
        File.WriteAllTextAsync(Path.Combine(admin, FollowedFile), $"{at.Ref}\n{at.Tip}\n", CancellationToken.None);

    private static Located? ReadFollowed(string? admin)
    {
        if (admin is null || Path.Combine(admin, FollowedFile) is var file && !File.Exists(file))
            return null;
        return File.ReadAllLines(file) is [var name, var tip, ..] ? new Located(name, tip) : null;
    }

    /// <summary>
    /// Brings the ref of a job's worktree to its HEAD, as git does with a checked out branch: without it a commit made there
    /// is lost with the worktree. Does nothing for any other worktree. Throws when somebody else moved the ref.
    /// </summary>
    public async Task SaveHeadAsync(string worktree, CancellationToken ct = default)
    {
        if (!await TrySaveHeadAsync(worktree, forwardOnly: false, ct).ConfigureAwait(false))
            throw new GitException($"The commits of {worktree} were not kept: its ref was moved meanwhile.");
    }

    private async Task<bool> TrySaveHeadAsync(string worktree, bool forwardOnly, CancellationToken ct)
    {
        var admin = FindAdminDirectory(worktree);
        if (ReadFollowed(admin) is not { } at)
            return true;
        // Detached, the file has the commit itself; a worker may have checked out a branch of its own.
        var head = (await File.ReadAllTextAsync(Path.Combine(admin!, "HEAD"), ct).ConfigureAwait(false)).Trim();
        if (head.StartsWith("ref:", StringComparison.Ordinal))
            head = await ResolveCommitAsync(worktree, "HEAD", ct).ConfigureAwait(false) ?? at.Tip;
        if (head == at.Tip)
            return true;
        if (forwardOnly && !await IsAncestorAsync(worktree, at.Tip, head, ct).ConfigureAwait(false))
            return false;
        // The commit exists already: stopping between the ref and the note would make the next save fail.
        if (!(await git.RunAsync(worktree, ["update-ref", at.Ref, head, at.Tip], CancellationToken.None).ConfigureAwait(false)).Success)
            return false;
        await WriteFollowedAsync(admin!, at with { Tip = head }).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// <c>git worktree add</c>. <see cref="RemoveWorktreeAsync"/> prunes at most once a minute, so a stale registration
    /// of the same path or branch may still be around: on failure it is pruned and the add is tried once more.
    /// </summary>
    private async Task AddWorktreeAsync(string repo, string path, IReadOnlyList<string> args, CancellationToken ct)
    {
        var first = await RunAddAsync(repo, path, args, check: false, ct).ConfigureAwait(false);
        if (first.Success)
            return;
        await PruneWorktreesAsync(repo, ct).ConfigureAwait(false);
        await RunAddAsync(repo, path, args, check: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one <c>git worktree add</c> for <paramref name="path"/>. Cancelled while git runs, the killed add leaves its
    /// registration locked ("initializing"): <c>git worktree prune</c> keeps a locked one, so its branch would stay
    /// "checked out" and <c>git branch -D</c> would refuse it for good. That registration and the half-made working copy
    /// are removed before the cancellation goes on.
    /// </summary>
    private async Task<GitResult> RunAddAsync(string repo, string path, IReadOnlyList<string> args, bool check, CancellationToken ct)
    {
        try
        {
            var result = await git.RunAsync(repo, args, ct).ConfigureAwait(false);
            if (check && !result.Success)
                throw new GitException($"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr.Trim()}");
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AbandonInterruptedAddAsync(repo, path).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Removes what an interrupted <c>git worktree add</c> of <paramref name="path"/> left: its registration under
    /// <c>$GIT_COMMON_DIR/worktrees</c>, locked or not, and the working copy. Only a registration of that very path is
    /// touched; a failure leaves things as they were.
    /// </summary>
    internal async Task AbandonInterruptedAddAsync(string repo, string path)
    {
        try
        {
            var common = await git.RunAsync(repo, ["rev-parse", "--git-common-dir"], CancellationToken.None).ConfigureAwait(false);
            if (common.Success && common.StdOut.Trim() is { Length: > 0 } dir)
            {
                var worktreesDir = Path.Combine(Path.GetFullPath(dir, Path.GetFullPath(repo)), "worktrees");
                var dotGit = Path.GetFullPath(Path.Combine(path, ".git"));
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (Directory.Exists(worktreesDir))
                {
                    foreach (var admin in Directory.EnumerateDirectories(worktreesDir))
                    {
                        var back = Path.Combine(admin, "gitdir");
                        // Killed before it wrote gitdir, the registration is known only by its name (the path's last part).
                        var ours = File.Exists(back)
                            ? string.Equals(Path.GetFullPath(File.ReadAllText(back).Trim(), admin), dotGit, comparison)
                            : string.Equals(Path.GetFileName(admin), name, comparison);
                        if (ours)
                            Directory.Delete(admin, recursive: true);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or GitException)
        {
        }
        try
        {
            if (Directory.Exists(path))
                await DeleteDirectoryAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Brings a persistent worktree (the verification pool) back to a clean checkout of <paramref name="commit"/>:
    /// tracked files are forced to it, untracked and ignored files go away, except the dependency and build folders
    /// that make the next run cheaper (<c>node_modules</c>, <c>obj</c>, <c>bin</c>, <c>.capataz-deps</c>, <c>.testmondata</c>).
    /// </summary>
    public async Task ResetWorktreeAsync(string worktreePath, string commit, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktreePath, ["checkout", "--force", "--detach", "--quiet", commit], ct).ConfigureAwait(false);
        await git.RunCheckedAsync(
            worktreePath,
            ["clean", "-fdxq", "-e", "node_modules", "-e", "obj", "-e", "bin", "-e", ".capataz-deps", "-e", ".testmondata", "-e", ".capataz-artifacts"],
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts <c>git merge --no-commit --no-ff</c> of <paramref name="branch"/>, leaving any conflict in place.
    /// Returns the conflicting files (empty = clean merge, still to be committed with <see cref="CommitMergeAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<string>> StartMergeAsync(string worktree, string branch, CancellationToken ct = default)
    {
        var merge = await git.RunAsync(worktree, [.. await CommitConfigAsync(worktree, ct).ConfigureAwait(false), .. MergeDriverConfig(), "merge", "--no-commit", "--no-ff", "--no-stat", "--end-of-options", branch], ct).ConfigureAwait(false);
        if (merge.Success)
            return [];
        var unmerged = await git.RunAsync(worktree, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
        var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length == 0)
            throw new GitException($"git merge {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()} {merge.StdOut.Trim()}".Trim());
        return files;
    }

    /// <summary>
    /// Stages everything but the state HyperFrames keeps beside the project (history, check reports, snapshots): each
    /// worker that runs it writes its own, and the branches of two scenes would conflict on it.
    /// </summary>
    private static readonly string[] StageAll = ["add", "-A", "--", ".", ":(exclude,glob)**/.hyperframes/**"];

    /// <summary>Stages everything, commits (concluding a merge in progress) and returns the new HEAD.</summary>
    public async Task<string> CommitMergeAsync(string worktree, string message, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktree, StageAll, ct).ConfigureAwait(false);
        await StageIgnoredAsync(worktree, ct).ConfigureAwait(false);
        await git.RunCheckedAsync(worktree, [.. await CommitConfigAsync(worktree, ct).ConfigureAwait(false), "commit", "--quiet", "--allow-empty", "-m", message], ct).ConfigureAwait(false);
        await SaveHeadAsync(worktree, ct).ConfigureAwait(false);
        return (await git.RunCheckedAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
    }

    /// <summary>The last commit two histories have in common; null when they have none.</summary>
    public async Task<string?> MergeBaseAsync(string repo, string one, string other, CancellationToken ct = default)
    {
        var found = await git.RunAsync(repo, ["merge-base", "--end-of-options", one, other], ct).ConfigureAwait(false);
        return found.Success ? found.StdOut.Split('\n')[0].Trim() : null;
    }

    /// <summary>
    /// The commit that <see cref="StartMergeAsync"/> plus <see cref="CommitMergeAsync"/> would write on
    /// <paramref name="head"/>, built with <c>git merge-tree --write-tree</c>: no worktree, no branch moved. Null on a
    /// conflict. No Mergiraf here: a conflict is for the worktree merge to settle or report.
    /// </summary>
    public async Task<string?> MergeInMemoryAsync(string repo, string head, string branch, string message, CancellationToken ct)
    {
        var tip = await ResolveCommitAsync(repo, branch, ct).ConfigureAwait(false)
            ?? throw new GitException($"git merge {branch} failed: not a commit");
        var merge = await git.RunAsync(repo, ["merge-tree", "--write-tree", head, tip], ct).ConfigureAwait(false);
        if (merge.ExitCode == 1)
            return null;
        if (!merge.Success)
            throw new GitException($"git merge-tree {head} {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()}");
        var tree = merge.StdOut.Split('\n')[0].Trim();
        // Like "merge --no-ff" followed by "commit --allow-empty": a branch already in head adds no second parent.
        string[] parents = await IsAncestorAsync(repo, tip, head, ct).ConfigureAwait(false) ? ["-p", head] : ["-p", head, "-p", tip];
        var commit = await git.RunCheckedAsync(
            repo, [.. await CommitConfigAsync(repo, ct).ConfigureAwait(false), "commit-tree", tree, .. parents, "-m", message], ct).ConfigureAwait(false);
        return commit.Trim();
    }

    private sealed record IgnoredOutputs(IReadOnlyList<string> Globs, IReadOnlyList<string> Except, IReadOnlyList<string> Copied)
    {
        /// <summary>What a commit left out because nobody changed it since the setup.</summary>
        public ConcurrentDictionary<string, byte> LeftOut { get; } = new(StringComparer.Ordinal);

        /// <summary>By worktree, what was there before the work began.</summary>
        public ConcurrentDictionary<string, IReadOnlyDictionary<string, FileMark>> Before { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>By worktree, the files that are neither ignored nor in a commit and were there before the work began.</summary>
        public ConcurrentDictionary<string, IReadOnlyDictionary<string, FileMark>> Generated { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct FileMark(long Length, DateTime Written)
    {
        public static FileMark Of(string worktree, string name)
        {
            var file = new FileInfo(Path.Combine(worktree, name));
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : default;
        }
    }

    private readonly ConcurrentDictionary<string, IgnoredOutputs> _ignoredOutputs = new(StringComparer.Ordinal);

    /// <summary>
    /// Until disposed, <see cref="CommitAllAsync"/> and <see cref="CommitMergeAsync"/> on a branch that starts with <paramref name="branchPrefix"/> also take the
    /// ignored files that match <paramref name="globs"/>. A glob that starts with a wildcard takes none: it would reach
    /// whatever the repository ignores.
    /// </summary>
    /// <param name="except">Files and folders, relative to the repository, never taken.</param>
    /// <param name="copied">Those of <paramref name="except"/> the setup put in the worktree: <see cref="LeftBySetup"/> names them.</param>
    public IDisposable CommitIgnored(string branchPrefix, IReadOnlyList<string> globs, IReadOnlyList<string> except,
        IReadOnlyList<string>? copied = null)
    {
        var anchored = globs.Select(Slashes).Where(g => g.Split('/')[0] is { Length: > 0 } first && first.IndexOfAny(['*', '?']) < 0);
        var outputs = new IgnoredOutputs([.. anchored], [.. except.Select(Slashes)], [.. (copied ?? []).Select(Slashes)]);
        _ignoredOutputs[branchPrefix] = outputs;
        return new Registration(() => _ignoredOutputs.TryRemove(new(branchPrefix, outputs)));

        static string Slashes(string path)
        {
            path = path.Replace('\\', '/').TrimEnd('/');
            return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        }
    }

    /// <summary>The files the setup left in the worktrees of these branches that no commit took, while <see cref="CommitIgnored"/> lasts.</summary>
    public IReadOnlyList<string> LeftBySetup(string branchPrefix) =>
        _ignoredOutputs.TryGetValue(branchPrefix, out var outputs) ? [.. outputs.LeftOut.Keys.Order(StringComparer.Ordinal)] : [];

    private sealed class Registration(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    /// <summary>
    /// Called when a worktree is ready and nobody worked in it yet: the files git does not have that are there already, such as
    /// what the setup command generated, are not work, and <see cref="CommitAllAsync"/> takes them only once they change. Only for
    /// a job that asked for its ignored outputs.
    /// </summary>
    public async Task RecordIgnoredAsync(string worktree, CancellationToken ct = default)
    {
        if (await OutputsOfAsync(worktree, ct).ConfigureAwait(false) is { } registered)
            registered.Generated[Path.GetFullPath(worktree)] =
                (await git.RunCheckedAsync(worktree, ["ls-files", "-z", "-o", "--exclude-standard"], ct).ConfigureAwait(false))
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries).ToDictionary(f => f, f => FileMark.Of(worktree, f), StringComparer.Ordinal);
        if (await IgnoredOutputsAsync(worktree, ct).ConfigureAwait(false) is not { } found)
            return;
        found.Outputs.Before[Path.GetFullPath(worktree)] = found.Files.ToDictionary(f => f, f => FileMark.Of(worktree, f), StringComparer.Ordinal);
    }

    private async Task StageIgnoredAsync(string worktree, CancellationToken ct)
    {
        if (!_ignoredOutputs.IsEmpty && await OutputsOfAsync(worktree, ct).ConfigureAwait(false) is { } registered
            && registered.Generated.GetValueOrDefault(Path.GetFullPath(worktree)) is { Count: > 0 } generated)
            foreach (var chunk in generated.Where(g => g.Value != default && g.Value == FileMark.Of(worktree, g.Key)).Select(g => g.Key).Chunk(100))
            {
                foreach (var file in chunk)
                    registered.LeftOut.TryAdd(file, 0);
                await git.RunCheckedAsync(worktree, ["--literal-pathspecs", "reset", "-q", "--", .. chunk], ct).ConfigureAwait(false);
            }
        if (await IgnoredOutputsAsync(worktree, ct).ConfigureAwait(false) is not { } found)
            return;
        var before = found.Outputs.Before.GetValueOrDefault(Path.GetFullPath(worktree));
        var written = found.Files.Where(f => before is null || !before.TryGetValue(f, out var mark) || mark != FileMark.Of(worktree, f)).ToList();
        foreach (var file in found.Files.Except(written))
            found.Outputs.LeftOut.TryAdd(file, 0);
        foreach (var chunk in written.Chunk(100))
            await git.RunCheckedAsync(worktree, ["--literal-pathspecs", "add", "-f", "--", .. chunk], ct).ConfigureAwait(false);
    }

    /// <summary>What the job the worktree's branch belongs to asked for; null when it asked for nothing.</summary>
    private async Task<IgnoredOutputs?> OutputsOfAsync(string worktree, CancellationToken ct)
    {
        if (_ignoredOutputs.IsEmpty)
            return null;
        var branch = ReadFollowed(FindAdminDirectory(worktree)) is { } followed
            ? JobRefs.Name(followed.Ref)
            : (await git.RunAsync(worktree, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false)).StdOut.Trim();
        return _ignoredOutputs.FirstOrDefault(o => branch.StartsWith(o.Key, StringComparison.Ordinal)).Value;
    }

    /// <summary>The ignored files of the worktree that are outputs of the job its branch belongs to; null when no job asked for them.</summary>
    private async Task<(IgnoredOutputs Outputs, IReadOnlyList<string> Files)?> IgnoredOutputsAsync(string worktree, CancellationToken ct)
    {
        if (await OutputsOfAsync(worktree, ct).ConfigureAwait(false) is not { Globs.Count: > 0 } outputs)
            return null;

        // In an output's glob a bracket is only a bracket; case does not matter, as in the checks.
        var specs = outputs.Globs.Select(g => ":(glob,icase)" + g.Replace("[", "\\["));
        var ignored = (await git.RunCheckedAsync(worktree, ["ls-files", "-z", "-o", "-i", "--exclude-standard", "--", .. specs], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => !f.Split('/').Any(s => s.StartsWith('.') || s == "node_modules")).ToList();
        foreach (var file in ignored.Where(f => In(outputs.Copied, f)))
            outputs.LeftOut.TryAdd(file, 0);
        return (outputs, [.. ignored.Where(f => !In(outputs.Except, f))]);

        static bool In(IReadOnlyList<string> places, string file) =>
            places.Any(p => file.Equals(p, StringComparison.OrdinalIgnoreCase) || file.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Stages everything and commits. Returns null when there is nothing to commit.</summary>
    public async Task<CommitInfo?> CommitAllAsync(string worktree, string message, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktree, StageAll, ct).ConfigureAwait(false);
        await StageIgnoredAsync(worktree, ct).ConfigureAwait(false);
        var staged = await git.RunCheckedAsync(worktree, ["diff", "--cached", "--name-only"], ct).ConfigureAwait(false);
        var files = staged.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length == 0)
            return null;
        await git.RunCheckedAsync(worktree, [.. await CommitConfigAsync(worktree, ct).ConfigureAwait(false), "commit", "--quiet", "-m", message], ct).ConfigureAwait(false);
        await SaveHeadAsync(worktree, ct).ConfigureAwait(false);
        var head = (await git.RunCheckedAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        return new CommitInfo(head, files);
    }

    /// <summary>
    /// Merges <paramref name="branches"/> into the worktree's HEAD, one after the other. On the first conflict the merge
    /// is aborted (the worktree is left clean) and the conflicting branch and files are reported.
    /// </summary>
    /// <param name="filesOf">
    /// The files each branch was asked to write; null when it is not known. A conflict in a file only one side was asked to
    /// write keeps the version of that side, and in a file neither was, the one already merged: the branches that fixed the
    /// same file of a dependency, each in its way, still come together.
    /// </param>
    public async Task<MergeResult> MergeAsync(
        string worktree, IReadOnlyList<string> branches, CancellationToken ct = default,
        Func<string, IReadOnlyList<string>?>? filesOf = null)
    {
        for (var i = 0; i < branches.Count; i++)
        {
            var branch = branches[i];
            var merge = await git.RunAsync(worktree, [.. await CommitConfigAsync(worktree, ct).ConfigureAwait(false), .. MergeDriverConfig(), "merge", "--no-edit", "--no-stat", "--end-of-options", branch], ct).ConfigureAwait(false);
            if (merge.Success)
                continue;

            var unmerged = await git.RunAsync(worktree, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
            var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (files.Length > 0 && filesOf is not null
                && await KeepOwnersAsync(worktree, files, [.. branches.Take(i)], branch, filesOf, ct).ConfigureAwait(false))
                continue;
            // Without a merge in progress (e.g. unknown branch) there is nothing to abort.
            await git.RunAsync(worktree, ["merge", "--abort"], CancellationToken.None).ConfigureAwait(false);
            await SaveHeadAsync(worktree, ct).ConfigureAwait(false);
            if (files.Length == 0)
                throw new GitException($"git merge {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()} {merge.StdOut.Trim()}".Trim());
            return new MergeResult(false, null, branch, files);
        }

        await SaveHeadAsync(worktree, ct).ConfigureAwait(false);
        var head = (await git.RunCheckedAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        return new MergeResult(true, head, null, []);
    }

    /// <summary>Ends the merge in progress with the version of who was asked to write each file. False when that does not decide it.</summary>
    private async Task<bool> KeepOwnersAsync(
        string worktree, string[] conflicts, string[] merged, string branch, Func<string, IReadOnlyList<string>?> filesOf, CancellationToken ct)
    {
        static bool Has(IReadOnlyList<string> files, string file) =>
            files.Any(f => string.Equals(f.Replace('\\', '/').TrimStart('.', '/'), file.TrimStart('.', '/'), StringComparison.OrdinalIgnoreCase));

        // Without a declaration there is no telling whose file it is.
        if (filesOf(branch) is not { Count: > 0 } incoming)
            return false;
        foreach (var file in conflicts)
        {
            var theirs = Has(incoming, file);
            if (theirs && merged.Any(b => filesOf(b) is not { Count: > 0 } files || Has(files, file)))
                return false;
            var taken = await git.RunAsync(worktree, ["checkout", theirs ? "--theirs" : "--ours", "--", file], ct).ConfigureAwait(false);
            // The side that is kept deleted the file: nothing to take.
            if (!taken.Success || !(await git.RunAsync(worktree, ["add", "--", file], ct).ConfigureAwait(false)).Success)
                return false;
        }
        return (await git.RunAsync(worktree, [.. await CommitConfigAsync(worktree, ct).ConfigureAwait(false), "commit", "--quiet", "--no-edit"], ct)
            .ConfigureAwait(false)).Success;
    }

    /// <summary>
    /// Removes a worktree directory and its registration. The branch stays, with what a worker committed there by itself.
    /// </summary>
    public async Task RemoveWorktreeAsync(string repo, string path, CancellationToken ct = default)
    {
        // Not `git worktree remove`: with installed dependencies it takes longer than git's timeout.
        if (Directory.Exists(path))
        {
            var admin = FindAdminDirectory(path);
            try
            {
                await TrySaveHeadAsync(path, forwardOnly: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GitException)
            {
                // A half-made worktree has nothing to keep.
            }
            DependencyShelf.Keep(repo, path, reaper);
            // Renamed away and deleted in the background; a folder that cannot be renamed (something still open inside it,
            // on Windows) is deleted here.
            if (!reaper.TryDiscard(path))
                await DeleteDirectoryAsync(path).ConfigureAwait(false);
            // The registration of this worktree goes away right now; `git worktree prune` is the slow part (it walks
            // every worktree of the repository) and only runs when the last one is more than a minute old.
            TryDeleteAdminDirectory(admin);
        }
        if (PruneDue(repo))
            await git.RunAsync(repo, ["worktree", "prune"], ct).ConfigureAwait(false);
    }

    /// <summary>Forces <c>git worktree prune</c>, ignoring the once-a-minute limit of <see cref="RemoveWorktreeAsync"/>.</summary>
    public async Task PruneWorktreesAsync(string repo, CancellationToken ct = default)
    {
        _lastPrune[PruneKey(repo)] = Stopwatch.GetTimestamp();
        await git.RunAsync(repo, ["worktree", "prune"], ct).ConfigureAwait(false);
    }

    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, long> _lastPrune = new();

    private static string PruneKey(string repo)
    {
        var full = Path.GetFullPath(repo);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    private bool PruneDue(string repo)
    {
        var key = PruneKey(repo);
        while (true)
        {
            var now = Stopwatch.GetTimestamp();
            if (!_lastPrune.TryGetValue(key, out var last))
            {
                if (_lastPrune.TryAdd(key, now))
                    return true;
                continue;
            }
            if (Stopwatch.GetElapsedTime(last, now) < PruneInterval)
                return false;
            if (_lastPrune.TryUpdate(key, now, last))
                return true;
        }
    }

    /// <summary>
    /// The <c>.git/worktrees/&lt;name&gt;</c> folder that registers the linked worktree at <paramref name="path"/>, or null
    /// when it is not one (or the registration does not point back at it).
    /// </summary>
    private static string? FindAdminDirectory(string path)
    {
        try
        {
            var root = Path.GetFullPath(path);
            var dotGit = Path.Combine(root, ".git");
            if (!File.Exists(dotGit))
                return null;
            const string prefix = "gitdir:";
            var line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
            if (line is null)
                return null;
            var admin = Path.GetFullPath(line[prefix.Length..].Trim(), root);
            if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(admin)), "worktrees", StringComparison.Ordinal))
                return null;
            var back = Path.Combine(admin, "gitdir");
            if (!File.Exists(back))
                return null;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var pointsTo = Path.GetFullPath(File.ReadAllText(back).Trim(), admin);
            return string.Equals(pointsTo, Path.GetFullPath(dotGit), comparison) ? admin : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void TryDeleteAdminDirectory(string? admin)
    {
        // A locked registration (an interrupted "worktree add") is left alone, as `git worktree prune` would.
        if (admin is null || !Directory.Exists(admin) || File.Exists(Path.Combine(admin, "locked")))
            return;
        try
        {
            Directory.Delete(admin, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next prune takes care of it.
        }
    }

    public async Task<bool> BranchExistsAsync(string repo, string branch, CancellationToken ct = default)
    {
        return await BranchTipAsync(repo, branch, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>The commit a branch is at; null when there is no such branch (a tag or a commit is not one).</summary>
    public async Task<string?> BranchTipAsync(string repo, string branch, CancellationToken ct = default)
    {
        // By its short name git finds the internal ref first, then the branch of an earlier version.
        var r = await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", JobRefs.IsInternal(branch) ? branch : JobRefs.Head(branch)], ct).ConfigureAwait(false);
        return r.Success ? r.StdOut.Trim() : null;
    }

    public async Task<bool> IsAncestorAsync(string repo, string ancestor, string descendant, CancellationToken ct = default)
    {
        var r = await git.RunAsync(repo, ["merge-base", "--is-ancestor", ancestor, descendant], ct).ConfigureAwait(false);
        return r.Success;
    }

    /// <summary>
    /// <paramref name="branches"/> without the ones another of them already contains: merging that other one brings them,
    /// with the conflicts among them settled as whoever merged them did.
    /// </summary>
    public async Task<IReadOnlyList<string>> OutermostAsync(string repo, IReadOnlyList<string> branches, CancellationToken ct = default)
    {
        var kept = branches.ToList();
        foreach (var branch in branches)
        {
            foreach (var other in kept.Where(b => b != branch).ToList())
            {
                if (!await IsAncestorAsync(repo, await RefAsync(repo, branch, ct).ConfigureAwait(false),
                        await RefAsync(repo, other, ct).ConfigureAwait(false), ct).ConfigureAwait(false))
                    continue;
                kept.Remove(branch);
                break;
            }
        }
        return kept;
    }

    /// <summary>Creates a branch at <paramref name="commit"/>, or moves an existing one there. One of a job is an internal ref.</summary>
    public async Task CreateBranchAsync(string repo, string branch, string commit, CancellationToken ct = default)
    {
        if (await RefAsync(repo, branch, ct).ConfigureAwait(false) is var name && name == JobRefs.Head(branch))
            await git.RunCheckedAsync(repo, ["branch", "-f", branch, commit], ct).ConfigureAwait(false);
        else
            await git.RunCheckedAsync(repo, ["update-ref", name, commit], ct).ConfigureAwait(false);
    }

    /// <summary>Points a branch at <paramref name="commit"/> (<c>git update-ref</c>); it may be checked out nowhere.</summary>
    public async Task MoveBranchAsync(string repo, string branch, string commit, CancellationToken ct = default) =>
        await git.RunCheckedAsync(repo, ["update-ref", await RefAsync(repo, branch, ct).ConfigureAwait(false), commit], ct).ConfigureAwait(false);

    /// <summary>
    /// Same as <see cref="MoveBranchAsync"/>, only when the branch is still at <paramref name="expectedTip"/>; false when it is not.
    /// </summary>
    public async Task<bool> TryMoveBranchAsync(
        string repo, string branch, string commit, string expectedTip, CancellationToken ct = default) =>
        (await git.RunAsync(repo, ["update-ref", await RefAsync(repo, branch, ct).ConfigureAwait(false), commit, expectedTip], ct).ConfigureAwait(false)).Success;

    /// <summary>
    /// Whether a branch is checked out in the repository or in one of its worktrees that still exist, other than <paramref name="except"/>.
    /// Never for an internal ref: git checks it out detached.
    /// </summary>
    public async Task<bool> IsCheckedOutAsync(string repo, string branch, string except, CancellationToken ct = default)
    {
        var r = await git.RunAsync(repo, ["for-each-ref", "--format=%(worktreepath)", JobRefs.Head(branch)], ct).ConfigureAwait(false);
        return r.Success && r.StdOut.Trim() is { Length: > 0 } path && Directory.Exists(path)
            && !string.Equals(Path.GetFullPath(path), Path.GetFullPath(except),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>Force-deletes a branch; does nothing when it does not exist.</summary>
    public async Task DeleteBranchAsync(string repo, string branch, CancellationToken ct = default)
    {
        if (await LocateAsync(repo, branch, ct).ConfigureAwait(false) is not { } found)
            return;
        if (found.Ref != JobRefs.Head(branch))
        {
            await git.RunCheckedAsync(repo, ["update-ref", "-d", found.Ref], ct).ConfigureAwait(false);
            return;
        }
        var deleted = await git.RunAsync(repo, ["branch", "-D", branch], ct).ConfigureAwait(false);
        if (deleted.Success)
            return;
        // A removed worktree still registered (prune is rate limited) keeps its branch "checked out".
        await PruneWorktreesAsync(repo, ct).ConfigureAwait(false);
        await git.RunAsync(repo, ["branch", "-D", branch], ct).ConfigureAwait(false);
    }

    public Task<string> DiffAsync(string repo, string from, string to, CancellationToken ct = default, IReadOnlyList<string>? paths = null)
    {
        var args = new List<string> { "diff", from, to };
        if (paths is { Count: > 0 })
        {
            args.Add("--");
            args.AddRange(paths);
        }
        return git.RunCheckedAsync(repo, args, ct);
    }

    /// <summary>The output of <c>git diff --name-status -M from to</c>.</summary>
    public Task<string> DiffNameStatusAsync(string repo, string from, string to, CancellationToken ct = default) =>
        git.RunCheckedAsync(repo, ["diff", "--name-status", "-M", from, to], ct);

    /// <summary>
    /// The staged version of the files <paramref name="include"/> accepts, without the ones in conflict. During a merge it is
    /// what the merge gave.
    /// </summary>
    public async Task<IReadOnlyList<StagedFile>> StagedFilesAsync(string worktree, Func<string, bool> include, CancellationToken ct = default)
    {
        var files = new List<StagedFile>();
        // "<mode> <object> <stage>\t<path>"; a stage above 0 is one side of a conflict.
        foreach (var entry in (await git.RunCheckedAsync(worktree, ["ls-files", "-s", "-z"], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            var fields = entry[..tab].Split(' ');
            var path = entry[(tab + 1)..];
            if (fields[2] == "0" && include(path))
                files.Add(new StagedFile(path, fields[0], fields[1]));
        }
        return files;
    }

    /// <summary>
    /// Stages everything and brings the files that are no longer as in <paramref name="files"/> back to it, whether or not
    /// somebody staged or committed the change in between. Returns the paths restored.
    /// </summary>
    public async Task<IReadOnlyList<string>> StageAndRestoreAsync(string worktree, IReadOnlyList<StagedFile> files, CancellationToken ct = default)
    {
        if (files.Count == 0)
            return [];
        await git.RunCheckedAsync(worktree, StageAll, ct).ConfigureAwait(false);
        var paths = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var now = await StagedFilesAsync(worktree, paths.Contains, ct).ConfigureAwait(false);
        var changed = files.Except(now).ToList();
        if (changed.Count == 0)
            return [];
        await git.RunCheckedAsync(worktree,
            ["update-index", "--add", "--replace", .. changed.SelectMany(f => new[] { "--cacheinfo", $"{f.Mode},{f.Object},{f.Path}" })],
            ct).ConfigureAwait(false);
        var restored = changed.Select(f => f.Path).ToList();
        await git.RunCheckedAsync(worktree, ["--literal-pathspecs", "checkout", "--", .. restored], ct).ConfigureAwait(false);
        return restored;
    }

    /// <summary>
    /// Every path that differs between two commits, with forward slashes. A rename counts as both of its paths, so code
    /// moved to a document still shows as a change of code.
    /// </summary>
    public async Task<IReadOnlyList<string>> ChangedFilesAsync(string repo, string from, string to, CancellationToken ct = default) =>
        (await git.RunCheckedAsync(repo, ["diff", "--name-only", "--no-renames", "-z", from, to], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Unlocks the registered worktrees whose directory no longer exists (an interrupted <c>worktree add</c> leaves them
    /// locked, and prune skips locked ones) and then prunes. Returns how many were unlocked.
    /// </summary>
    public async Task<int> RemoveStaleLocksAsync(string repo, CancellationToken ct = default)
    {
        var list = await git.RunAsync(repo, ["worktree", "list", "--porcelain"], ct).ConfigureAwait(false);
        var unlocked = 0;
        if (list.Success)
        {
            string? path = null;
            foreach (var raw in list.StdOut.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                    path = line["worktree ".Length..];
                else if (line.Length == 0)
                    path = null;
                else if (path is not null && (line == "locked" || line.StartsWith("locked ", StringComparison.Ordinal))
                    && !Directory.Exists(path))
                {
                    var result = await git.RunAsync(repo, ["worktree", "unlock", path], ct).ConfigureAwait(false);
                    if (result.Success)
                        unlocked++;
                }
            }
        }
        await PruneWorktreesAsync(repo, ct).ConfigureAwait(false);
        return unlocked;
    }

    /// <summary>The paths of a commit, relative and with forward slashes.</summary>
    public async Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct = default) =>
        (await git.RunCheckedAsync(repo, ["ls-tree", "-r", "-z", "--name-only", commit], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The text of a file of a commit; null when it is not there.</summary>
    public async Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct = default)
    {
        var shown = await git.RunAsync(repo, ["show", $"{commit}:{path}"], ct).ConfigureAwait(false);
        return shown.Success ? shown.StdOut : null;
    }

    /// <summary>
    /// Restores <paramref name="paths"/> in the worktree to their state in <paramref name="commit"/> (<c>git checkout
    /// commit -- paths</c>). Paths that do not exist in that commit are ignored. Returns the paths restored.
    /// </summary>
    public async Task<IReadOnlyList<string>> RestoreFromCommitAsync(
        string worktreePath, string commit, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0)
            return [];
        var tree = await git.RunCheckedAsync(
            worktreePath, ["--literal-pathspecs", "ls-tree", "-r", "-z", "--name-only", commit, "--", .. paths], ct).ConfigureAwait(false);
        var existing = tree.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (existing.Length == 0)
            return [];
        await git.RunCheckedAsync(worktreePath, ["--literal-pathspecs", "checkout", commit, "--", .. existing], ct).ConfigureAwait(false);
        return existing;
    }

    /// <summary>
    /// <c>git reset --hard</c>: moves the branch of the worktree to <paramref name="commit"/>, dropping
    /// the commits after it and any uncommitted change.
    /// </summary>
    public async Task ResetHardAsync(string worktreePath, string commit, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktreePath, ["reset", "--hard", "--quiet", commit], ct).ConfigureAwait(false);
        await SaveHeadAsync(worktreePath, ct).ConfigureAwait(false);
    }

    /// <summary><c>git reset --soft</c>: the same, but what those commits did stays staged. Git refuses it during a merge.</summary>
    public async Task ResetSoftAsync(string worktreePath, string commit, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktreePath, ["reset", "--soft", "--quiet", commit], ct).ConfigureAwait(false);
        await SaveHeadAsync(worktreePath, ct).ConfigureAwait(false);
    }

    internal static async Task DeleteDirectoryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // The folder itself a link: only the link goes.
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    Directory.Delete(path);
                    return;
                }
                // Junctions go first, alone: the recursive delete below fails on one.
                DirectoryLinks.RemoveLinksUnder(path);
                // Links (npm workspaces, junctions) are not followed: their targets are not ours to change.
                var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                // Only Windows refuses to delete a read-only file. Its attribute is not cleared: a file with a hard link shares it
                // with the original of the user. Asked file by file, since the entry in the folder may be out of date for a link.
                if (OperatingSystem.IsWindows())
                    foreach (var f in Directory.EnumerateFiles(path, "*", all))
                        if (File.GetAttributes(f).HasFlag(FileAttributes.ReadOnly))
                            WorktreeAssets.DeleteReadOnly(f);
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception) when (attempt < 5)
            {
                // Windows: a just-killed process may still hold handles for a moment.
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1))).ConfigureAwait(false);
            }
        }
    }
}
