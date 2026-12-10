using Capataz.Core.Api;
using Capataz.Core.Git;

namespace Capataz.Core.Jobs;

/// <summary>
/// Merges a branch into the branch checked out in the user's repository. This is the only place that touches the user's
/// branch: when the user asks for it, or on its own for a project that turned the automatic merge on.
/// </summary>
public sealed class BranchMerger(GitClient git)
{
    // One merge at a time: two merges into the same working tree would trample each other.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="testedBase">
    /// Set by the automatic merge: it only runs while the checkout still has the content the job started from, so that
    /// what lands is exactly what was tested and nothing left unmerged by an earlier job goes along.
    /// </param>
    public async Task<MergeResponse> MergeAsync(
        string repo, string branch, string jobId, CancellationToken ct, string? testedBase = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var head = await git.RunAsync(repo, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
            if (!head.Success || string.IsNullOrWhiteSpace(head.StdOut))
                return new MergeResponse(MergeStatuses.Detached, branch, null, "The repository is on a detached HEAD; check out a branch first.");
            var current = head.StdOut.Trim();

            // A merge of this job already in the branch, of the same content: after a crash between the merge and its
            // event, a resumed job rebuilds its integration branch (another commit, same files) and is merged once only.
            if (await EarlierMergeAsync(repo, branch, jobId, ct).ConfigureAwait(false) is { } earlier)
                return new MergeResponse(MergeStatuses.Merged, branch, earlier,
                    $"{branch} was already merged into {current} ({earlier[..Math.Min(10, earlier.Length)]}); nothing was changed.");

            // Untracked files do not block a merge of other paths; git itself refuses if one would be overwritten.
            var status = await git.RunCheckedAsync(repo, ["status", "--porcelain", "--untracked-files=no"], ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(status))
                return new MergeResponse(MergeStatuses.Dirty, branch, null, $"The working tree of '{current}' has uncommitted changes; commit or stash them first.");

            if (testedBase is not null && !await HasContentOfAsync(repo, testedBase, ct).ConfigureAwait(false))
                return new MergeResponse(MergeStatuses.Skipped, branch, null,
                    $"'{current}' is not where this job started: it has new commits, or earlier work of the thread is not merged.");

            var message = $"Merge {branch} {JobKey(jobId)}";
            var merge = await git.RunAsync(repo, [.. await IdentityAsync(repo, ct).ConfigureAwait(false),
                "merge", "--no-ff", "-m", message, "--end-of-options", branch], ct).ConfigureAwait(false);
            if (merge.Success)
            {
                var commit = (await git.RunCheckedAsync(repo, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
                return new MergeResponse(MergeStatuses.Merged, branch, commit, $"Merged {branch} into {current}.");
            }

            var unmerged = await git.RunAsync(repo, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
            // The abort must run even when the request was cancelled, so the repository is never left mid-merge.
            await git.RunAsync(repo, ["merge", "--abort"], CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(unmerged.StdOut))
                throw new GitException($"git merge {branch} failed ({merge.ExitCode}): {merge.StdErr.Trim()} {merge.StdOut.Trim()}".Trim());

            var files = unmerged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new MergeResponse(MergeStatuses.Conflict, branch, null,
                $"Merging {branch} into {current} conflicts in: {string.Join(", ", files)}. Nothing was changed.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The message every merge of a job writes; also the key that finds an earlier merge of the job.</summary>
    internal static string JobKey(string jobId) => $"(Capataz job {jobId})";

    /// <summary>
    /// The newest merge commit in HEAD's history written for <paramref name="jobId"/> whose merged side has the same
    /// files as <paramref name="branch"/>; null when there is none.
    /// </summary>
    private async Task<string?> EarlierMergeAsync(string repo, string branch, string jobId, CancellationToken ct)
    {
        var found = await git.RunAsync(repo,
            ["log", "--merges", "--fixed-strings", $"--grep={JobKey(jobId)}", "--format=%H", "-n", "1", "HEAD", "--"], ct).ConfigureAwait(false);
        var commit = found.Success ? found.StdOut.Trim() : "";
        if (commit.Length == 0)
            return null;
        var same = await git.RunAsync(repo, ["diff", "--quiet", "--end-of-options", $"{commit}^2", branch, "--"], ct).ConfigureAwait(false);
        return same.Success ? commit : null;
    }

    /// <summary>HEAD contains <paramref name="commit"/> and has the same files.</summary>
    private async Task<bool> HasContentOfAsync(string repo, string commit, CancellationToken ct) =>
        (await git.RunAsync(repo, ["merge-base", "--is-ancestor", commit, "HEAD"], ct).ConfigureAwait(false)).Success
        && (await git.RunAsync(repo, ["diff", "--quiet", commit, "HEAD"], ct).ConfigureAwait(false)).Success;

    /// <summary>The user's own git identity when configured; otherwise a fallback so the merge commit can be written.</summary>
    private async Task<string[]> IdentityAsync(string repo, CancellationToken ct)
    {
        var name = await git.RunAsync(repo, ["config", "user.name"], ct).ConfigureAwait(false);
        var email = await git.RunAsync(repo, ["config", "user.email"], ct).ConfigureAwait(false);
        return name.Success && email.Success && !string.IsNullOrWhiteSpace(name.StdOut) && !string.IsNullOrWhiteSpace(email.StdOut)
            ? []
            : ["-c", "user.name=Capataz", "-c", "user.email=capataz@localhost"];
    }
}
