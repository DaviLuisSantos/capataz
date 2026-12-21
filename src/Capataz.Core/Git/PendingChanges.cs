namespace Capataz.Core.Git;

/// <summary>
/// How many files of a working tree have changes that are not committed (modified, staged or new). The prompt box asks
/// it to warn when a job starts from a branch and so leaves those changes out.
/// </summary>
public sealed class PendingChanges(GitClient? git = null, TimeSpan? limit = null)
{
    private readonly GitClient _git = git ?? new GitClient();
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(5);

    /// <summary>The count; zero when the folder is missing, is not a repository, git fails or takes too long.</summary>
    public async Task<int> CountAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return 0;
        using var limit = new CancellationTokenSource(_limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            var status = await _git.RunAsync(
                path, ["--no-optional-locks", "status", "--porcelain", "--untracked-files=normal"], linked.Token).ConfigureAwait(false);
            return status.Success
                ? status.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length
                : 0;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return 0;
        }
    }
}
