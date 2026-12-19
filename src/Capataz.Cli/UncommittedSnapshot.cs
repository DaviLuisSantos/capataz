using Capataz.Client.I18n;
using Capataz.Core.Git;

namespace Capataz.Cli;

/// <summary>
/// Detects uncommitted work and can capture it as a throwaway commit without touching the worktree,
/// the real index, HEAD or any branch (the commit is only reachable by its SHA).
/// </summary>
public static class UncommittedSnapshot
{
    /// <summary>Paths reported by <c>git status --porcelain</c> (empty when the tree is clean).</summary>
    public static async Task<IReadOnlyList<string>> PendingAsync(string repoDir, CancellationToken ct)
    {
        // --no-optional-locks: status must not refresh (rewrite) the real index.
        var r = await Proc.GitAsync(repoDir, ["--no-optional-locks", "status", "--porcelain", "--untracked-files=all"], null, ct);
        if (!r.Success)
            throw new InvalidOperationException(Texts.T("cli-reports.uncommittedSnapshot.statusFailed", ("repo", repoDir), ("error", Trim(r.StdErr))));
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Builds HEAD plus every non-ignored change (tracked edits, deletions and untracked files) in a temporary
    /// index (<c>GIT_INDEX_FILE</c>) and returns the SHA of a commit on top of HEAD.
    /// </summary>
    public static async Task<string> CreateAsync(string repoDir, CancellationToken ct)
    {
        var tempIndex = Path.Combine(Path.GetTempPath(), $"capataz-index-{Guid.NewGuid():N}");
        // The job's branch is built on this commit, so it reaches the user's history when the branch is merged.
        var identity = await GitIdentity.ResolveAsync(new GitClient(), repoDir, ct);
        var env = new Dictionary<string, string?>
        {
            ["GIT_INDEX_FILE"] = tempIndex,
            ["GIT_AUTHOR_NAME"] = identity.Name,
            ["GIT_AUTHOR_EMAIL"] = identity.Email,
            ["GIT_COMMITTER_NAME"] = identity.Name,
            ["GIT_COMMITTER_EMAIL"] = identity.Email,
        };
        try
        {
            await CheckedAsync(repoDir, ["read-tree", "HEAD"], env, ct);
            await CheckedAsync(repoDir, ["add", "-A"], env, ct);
            var tree = (await CheckedAsync(repoDir, ["write-tree"], env, ct)).Trim();
            var sha = (await CheckedAsync(repoDir,
                ["-c", "commit.gpgsign=false", "commit-tree", tree, "-p", "HEAD", "-m", "capataz: uncommitted snapshot"],
                env, ct)).Trim();
            return sha;
        }
        finally
        {
            TryDelete(tempIndex);
            TryDelete(tempIndex + ".lock");
        }
    }

    private static async Task<string> CheckedAsync(string repoDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> env, CancellationToken ct)
    {
        var r = await Proc.GitAsync(repoDir, args, env, ct);
        if (!r.Success)
            throw new InvalidOperationException(Texts.T("cli-reports.uncommittedSnapshot.commandFailed", ("command", string.Join(' ', args)), ("code", r.ExitCode), ("error", Trim(r.StdErr))));
        return r.StdOut;
    }

    private static string Trim(string s) => s.Trim();

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
