using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>Gives the lead a folder with the base commit of the job.</summary>
internal sealed class LeadCheckouts(SharedWorktreePool? sharedWorktrees, WorktreeManager worktrees, DataPaths paths, ILogger logger,
    Func<JobCreated, CancellationToken, Task<IReadOnlyList<WorkspaceAttachment>>> attachments)
{
    /// <summary>
    /// The base commit checked out for the lead, which only reads it: the repository's shared read-only worktree when it
    /// is free, else a throwaway checkout, else the repository itself. Texts attached to the project go only into a
    /// throwaway one: the others are not of this job alone.
    /// </summary>
    internal async Task<LeadCheckout> LeadCheckoutAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        IReadOnlyList<WorkspaceAttachment> texts = [.. (await attachments(job, ct).ConfigureAwait(false)).Where(a => a.IsText)];
        if (sharedWorktrees is not null && texts.Count == 0)
        {
            try
            {
                if (await sharedWorktrees.TryAcquireAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false) is { } lease)
                    return new LeadCheckout(lease.Path, () => lease.DisposeAsync().AsTask());
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Job {JobId}: the shared worktree could not be used; the lead gets its own checkout", jobId);
            }
        }

        var path = Path.Combine(paths.WorktreesDirectory, $"lead-{jobId[^Math.Min(8, jobId.Length)..]}");
        try
        {
            if (Directory.Exists(path))
                await worktrees.RemoveWorktreeAsync(job.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
            await worktrees.CreateDetachedWorktreeAsync(job.RepoPath, path, job.BaseCommit, ct).ConfigureAwait(false);
            WorkspaceAttachments.CopyInto(path, texts);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the lead reads the repository as checked out", jobId);
            return new LeadCheckout(job.RepoPath, null);
        }

        return new LeadCheckout(path, async () =>
        {
            try
            {
                await worktrees.RemoveWorktreeAsync(job.RepoPath, path, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove the lead worktree {Path}", path);
            }
        });
    }
}

/// <summary>A folder the lead reads; disposing it gives it back.</summary>
internal sealed class LeadCheckout(string path, Func<Task>? remove) : IAsyncDisposable
{
    public string Directory => path;

    public async ValueTask DisposeAsync()
    {
        if (remove is not null)
            await remove().ConfigureAwait(false);
    }
}
