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

            // Untracked files do not block a merge of other paths; git itself refuses if one would be overwritten.
            var status = await git.RunCheckedAsync(repo, ["status", "--porcelain", "--untracked-files=no"], ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(status))
                return new MergeResponse(MergeStatuses.Dirty, branch, null, $"The working tree of '{current}' has uncommitted changes; commit or stash them first.");

            if (testedBase is not null && !await HasContentOfAsync(repo, testedBase, ct).ConfigureAwait(false))
                return new MergeResponse(MergeStatuses.Skipped, branch, null,
                    $"'{current}' is not where this job started: it has new commits, or earlier work of the thread is not merged.");

            var message = $"Merge {branch} (Capataz job {jobId})";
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
