namespace Capataz.Core.Git;

public sealed record CommitInfo(string Commit, IReadOnlyList<string> Files);

public sealed record MergeResult(bool Succeeded, string? HeadCommit, string? ConflictBranch, IReadOnlyList<string> ConflictFiles);

/// <summary>Creates, commits in and removes git worktrees for tasks.</summary>
public sealed class WorktreeManager(GitClient git)
{
    // Commits made by Capataz must not depend on the machine's identity or signing setup.
    private static readonly string[] CommitConfig =
        ["-c", "user.name=Capataz", "-c", "user.email=capataz@localhost", "-c", "commit.gpgsign=false"];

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

    public async Task CreateBranchWorktreeAsync(string repo, string path, string branch, string commit, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await git.RunCheckedAsync(repo, ["worktree", "add", "-b", branch, path, commit], ct).ConfigureAwait(false);
    }

    public async Task CreateDetachedWorktreeAsync(string repo, string path, string commit, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await git.RunCheckedAsync(repo, ["worktree", "add", "--detach", path, commit], ct).ConfigureAwait(false);
    }

    /// <summary>Checks out an existing branch into a new worktree.</summary>
    public async Task CreateWorktreeOnBranchAsync(string repo, string path, string branch, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await git.RunCheckedAsync(repo, ["worktree", "add", path, branch], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts <c>git merge --no-commit --no-ff</c> of <paramref name="branch"/>, leaving any conflict in place.
    /// Returns the conflicting files (empty = clean merge, still to be committed with <see cref="CommitMergeAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<string>> StartMergeAsync(string worktree, string branch, CancellationToken ct = default)
    {
        var merge = await git.RunAsync(worktree, [.. CommitConfig, "merge", "--no-commit", "--no-ff", "--no-stat", "--end-of-options", branch], ct).ConfigureAwait(false);
        if (merge.Success)
            return [];
        var unmerged = await git.RunAsync(worktree, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
        var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length == 0)
            throw new GitException($"git merge {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()} {merge.StdOut.Trim()}".Trim());
        return files;
    }

    /// <summary>Stages everything, commits (concluding a merge in progress) and returns the new HEAD.</summary>
    public async Task<string> CommitMergeAsync(string worktree, string message, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktree, ["add", "-A"], ct).ConfigureAwait(false);
        await git.RunCheckedAsync(worktree, [.. CommitConfig, "commit", "--quiet", "--allow-empty", "-m", message], ct).ConfigureAwait(false);
        return (await git.RunCheckedAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
    }

    /// <summary>Stages everything and commits. Returns null when there is nothing to commit.</summary>
    public async Task<CommitInfo?> CommitAllAsync(string worktree, string message, CancellationToken ct = default)
    {
        await git.RunCheckedAsync(worktree, ["add", "-A"], ct).ConfigureAwait(false);
        var staged = await git.RunCheckedAsync(worktree, ["diff", "--cached", "--name-only"], ct).ConfigureAwait(false);
        var files = staged.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length == 0)
            return null;
        await git.RunCheckedAsync(worktree, [.. CommitConfig, "commit", "--quiet", "-m", message], ct).ConfigureAwait(false);
        var head = (await git.RunCheckedAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        return new CommitInfo(head, files);
    }

    /// <summary>
    /// Merges <paramref name="branches"/> into the worktree's HEAD, one after the other. On the first conflict the merge
    /// is aborted (the worktree is left clean) and the conflicting branch and files are reported.
    /// </summary>
    public async Task<MergeResult> MergeAsync(string worktree, IReadOnlyList<string> branches, CancellationToken ct = default)
    {
        foreach (var branch in branches)
        {
            var merge = await git.RunAsync(worktree, [.. CommitConfig, "merge", "--no-edit", "--no-stat", "--end-of-options", branch], ct).ConfigureAwait(false);
            if (merge.Success)
                continue;

            var unmerged = await git.RunAsync(worktree, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
            var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // Without a merge in progress (e.g. unknown branch) there is nothing to abort.
            await git.RunAsync(worktree, ["merge", "--abort"], CancellationToken.None).ConfigureAwait(false);
            if (files.Length == 0)
                throw new GitException($"git merge {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()} {merge.StdOut.Trim()}".Trim());
            return new MergeResult(false, null, branch, files);
        }

        var head = (await git.RunCheckedAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        return new MergeResult(true, head, null, []);
    }

    /// <summary>Removes a worktree directory and its registration. Never touches the branch.</summary>
    public async Task RemoveWorktreeAsync(string repo, string path, CancellationToken ct = default)
    {
        // Not `git worktree remove`: with installed dependencies it takes longer than git's timeout.
        if (Directory.Exists(path))
            await DeleteDirectoryAsync(path).ConfigureAwait(false);
        await git.RunAsync(repo, ["worktree", "prune"], ct).ConfigureAwait(false);
    }

    public async Task<bool> BranchExistsAsync(string repo, string branch, CancellationToken ct = default)
    {
        var r = await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], ct).ConfigureAwait(false);
        return r.Success;
    }

    public async Task<bool> IsAncestorAsync(string repo, string ancestor, string descendant, CancellationToken ct = default)
    {
        var r = await git.RunAsync(repo, ["merge-base", "--is-ancestor", ancestor, descendant], ct).ConfigureAwait(false);
        return r.Success;
    }

    /// <summary>Force-deletes a local branch (<c>git branch -D</c>); does nothing when the branch does not exist.</summary>
    public async Task DeleteBranchAsync(string repo, string branch, CancellationToken ct = default)
    {
        if (!await BranchExistsAsync(repo, branch, ct).ConfigureAwait(false))
            return;
        await git.RunAsync(repo, ["branch", "-D", branch], ct).ConfigureAwait(false);
    }

    public Task<string> DiffAsync(string repo, string from, string to, CancellationToken ct = default) =>
        git.RunCheckedAsync(repo, ["diff", from, to], ct);

    /// <summary>
    /// <c>git reset --hard</c>: moves the branch checked out in the worktree to <paramref name="commit"/>, dropping
    /// the commits after it and any uncommitted change.
    /// </summary>
    public Task ResetHardAsync(string worktreePath, string commit, CancellationToken ct = default) =>
        git.RunCheckedAsync(worktreePath, ["reset", "--hard", "--quiet", commit], ct);

    private static async Task DeleteDirectoryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Links (npm workspaces, junctions) are not followed: their targets are not ours to change.
                var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var f in Directory.EnumerateFiles(path, "*", all))
                    File.SetAttributes(f, FileAttributes.Normal);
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
