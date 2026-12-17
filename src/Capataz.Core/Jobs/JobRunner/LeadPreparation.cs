using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Memory;
using Capataz.Core.Stats;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// What is made ready before the lead plans: the repository map and memory, the web research, the explorer's handoff and a
/// warm verification slot. None of it fails the job.
/// </summary>
internal sealed class LeadPreparation(
    IRepoMemoryStore? memory, ILeadExplorer? explorer, IWebResearcher? webResearcher, JobVerifier verifier,
    IOptions<CapatazOptions> options, ILogger logger)
{
    private readonly GitClient _git = new();

    /// <summary>The repository map at the job's base commit, or null when it is turned off or cannot be built.</summary>
    internal async Task<string?> RepoMapAsync(JobCreated job, CancellationToken ct)
    {
        var leadOptions = options.Value.Lead;
        return leadOptions.RepoMap
            ? await RepoMap.BuildAsync(
                    _git, job.RepoPath, job.BaseCommit, leadOptions.RepoMapMaxChars, ct, leadOptions.RepoMapSymbols, job.Prompt)
                .ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// The repository memory relevant to the request, formatted for the prompts; null when it is off, there is no store,
    /// nothing is relevant or the store fails (a failure is only logged).
    /// </summary>
    internal async Task<string?> MemoryAsync(JobCreated job, CancellationToken ct)
    {
        var o = options.Value.Memory;
        if (!o.Enabled || memory is null)
            return null;
        try
        {
            var items = await memory.RelevantAsync(
                ArmStatistics.RepoKey(job.RepoPath), job.Prompt, [], o.MaxItems, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            return RepoMemoryFormat.Render(items);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning(ex, "Could not read the repository memory of {Repo}", job.RepoPath);
            return null;
        }
    }

    /// <summary>
    /// The rendered handoff of the explorer for the lead prompt; null without an explorer, when it fails (recorded as its
    /// scout.finished) or when it says nothing. Never fails the job.
    /// </summary>
    internal async Task<string?> ExploreAsync(
        string jobId, JobCreated job, string directory, string worker, string? repoMap, CancellationToken ct)
    {
        if (explorer is null)
            return null;
        try
        {
            var handoff = await explorer.ExploreAsync(jobId, job, directory, worker, repoMap, ct).ConfigureAwait(false);
            if (handoff is null)
                return null;
            var leadOptions = options.Value.Lead;
            var text = leadOptions.ExplorerSingleShot && leadOptions.ExplorerMaxContextChars > 0
                ? ExplorerHandoffFormat.RenderWithContext(
                    handoff, directory, leadOptions.ExplorerMaxHandoffChars, leadOptions.ExplorerMaxContextChars)
                : ExplorerHandoffFormat.Render(handoff, leadOptions.ExplorerMaxHandoffChars);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: the explorer failed; the lead plans without it", jobId);
            return null;
        }
    }

    internal async Task<string?> WebResearchAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        if (webResearcher is null || !options.Value.Lead.WebResearch)
            return null;
        try
        {
            return await webResearcher.ResearchAsync(job.Prompt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: web research failed; continuing without it", jobId);
            return null;
        }
    }

    /// <summary>
    /// With the warm pool and <see cref="CapatazOptions.PrewarmOnPlan"/> on, readies a verification slot at the base commit
    /// while the lead plans. Not awaited: it never delays or fails the job; an error is only logged.
    /// </summary>
    internal void PrewarmVerification(string jobId, JobCreated job)
    {
        var o = options.Value;
        if (!o.WarmPool || !o.PrewarmOnPlan)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await verifier.PrewarmAsync(jobId, job.RepoPath, job.BaseCommit, job.BuildCommand, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Job {JobId}: the verification prewarm failed", jobId);
            }
        });
    }
}
