namespace Capataz.Core.Git;

/// <summary>
/// The working tree of a repository as a throwaway commit on top of HEAD: tracked edits, deletions and untracked files
/// that are not ignored. It is built in a temporary index, so the real index, HEAD, the branches and the files are not
/// touched. A job starts from it to see the user's uncommitted changes; <see cref="Jobs.BranchMerger"/> keeps it out of
/// the history when the job is merged.
/// </summary>
public static class WorkingSnapshot
{
    /// <summary>The message of the commit; it is how a branch that stands on a snapshot is recognized.</summary>
    public const string Subject = "capataz: uncommitted snapshot";

    public static async Task<string> CreateAsync(GitClient git, string repo, CancellationToken ct)
    {
        using var index = new TemporaryIndex(git, repo);
        var tree = await index.WriteWorkingTreeAsync(ct).ConfigureAwait(false);
        var identity = await GitIdentity.ResolveAsync(git, repo, ct).ConfigureAwait(false);
        return (await git.RunCheckedAsync(repo,
            [.. identity.Config, "-c", "commit.gpgsign=false", "commit-tree", tree, "-p", "HEAD", "-m", Subject], ct)
            .ConfigureAwait(false)).Trim();
    }

    /// <summary>The snapshot, or null when the working tree has nothing that is not in HEAD.</summary>
    public static async Task<string?> CreateIfDirtyAsync(GitClient git, string repo, CancellationToken ct)
    {
        var status = await git.RunCheckedAsync(repo, ["--no-optional-locks", "status", "--porcelain"], ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(status) ? null : await CreateAsync(git, repo, ct).ConfigureAwait(false);
    }
}

/// <summary>An index file of its own for git commands that must not touch the repository's index.</summary>
internal sealed class TemporaryIndex(GitClient git, string repo) : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"capataz-index-{Guid.NewGuid():N}");

    public async Task<string> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await git.RunAsync(repo, args, new Dictionary<string, string> { ["GIT_INDEX_FILE"] = _path }, ct)
            .ConfigureAwait(false);
        if (!result.Success)
            throw new GitException($"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr.Trim()}");
        return result.StdOut;
    }

    /// <summary>The tree of the files as they are now. The index is left matching them, ready for <c>read-tree -u</c>.</summary>
    public async Task<string> WriteWorkingTreeAsync(CancellationToken ct)
    {
        await RunAsync(["read-tree", "HEAD"], ct).ConfigureAwait(false);
        await RunAsync(["add", "-A"], ct).ConfigureAwait(false);
        return (await RunAsync(["write-tree"], ct).ConfigureAwait(false)).Trim();
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + ".lock" })
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
