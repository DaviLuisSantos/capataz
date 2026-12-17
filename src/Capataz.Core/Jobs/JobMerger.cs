using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

/// <summary>Merges the integration branch of a finished job when the user asks for it.</summary>
/// <param name="store">Where a done merge is recorded (job.merged); without one it is not recorded.</param>
public sealed class JobMerger(
    JobService jobs,
    GitClient git,
    BranchMerger merger,
    IEventStore store)
{
    /// <param name="source">Who asked for the merge: "ui", "cli", "mcp" or "auto".</param>
    public async Task<MergeResponse> MergeAsync(string jobId, CancellationToken ct, string source = "ui")
    {
        var state = await jobs.GetAsync(jobId, ct).ConfigureAwait(false);
        if (state is null)
            return new MergeResponse(MergeStatuses.NotFound, null, null, $"No job with id '{jobId}'.");
        if (!state.IsTerminal)
            return new MergeResponse(MergeStatuses.NotFinished, null, null, $"Job '{jobId}' is still running.");

        var repo = state.RepoPath;
        if (state.IntegrationBranch is not { } branch
            || (await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], ct).ConfigureAwait(false)) is not { Success: true })
            return new MergeResponse(MergeStatuses.NoIntegration, state.IntegrationBranch, null, $"Job '{jobId}' has no integration branch.");

        var result = await merger.MergeAsync(repo, branch, jobId, ct).ConfigureAwait(false);
        if (store is not null && result.Status == MergeStatuses.Merged)
            await store.AppendAsync(jobId, JobEventTypes.JobMerged, new JobMerged(result.Commit, source),
                new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        return result;
    }
}
