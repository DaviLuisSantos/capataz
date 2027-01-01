using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Memory;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// What is made ready before the lead plans: the repository map and memory, the web research, the explorer's handoff and a
/// warm verification slot. None of it fails the job.
/// </summary>
internal sealed class LeadPreparation(
    MemoryRecall recall, ProjectBoard board, ILeadExplorer? explorer, IWebResearcher? webResearcher, JobVerifier verifier, IWorkerCatalog? catalog,
    IOptions<CapatazOptions> options, ILogger logger)
{
    private readonly ExplorerSwarm? _swarm = explorer is null ? null : new ExplorerSwarm(explorer, catalog, options, logger);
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
    /// The repository memory relevant to the request, formatted for the prompts and recorded as <c>memory.injected</c>;
    /// null when it is off, nothing is relevant or the recall fails (a failure is only logged).
    /// </summary>
    internal Task<string?> MemoryAsync(string jobId, JobCreated job, CancellationToken ct) =>
        recall.ForJobAsync(jobId, job, ct);

    /// <inheritdoc cref="ProjectBoard.ForJobAsync"/>
    internal Task<BoardNote?> SessionsAsync(string jobId, JobCreated job, CancellationToken ct) =>
        board.ForJobAsync(jobId, job, ct);

    /// <summary>
    /// The rendered handoff of the explorer for the lead prompt; null without an explorer, when it fails (recorded as its
    /// scout.finished) or when it says nothing. Never fails the job.
    /// </summary>
    /// <param name="worker">The configured explorer; null = chosen among the workers of the job (only with <paramref name="focuses"/>).</param>
    /// <param name="focuses">One explorer for each of them, at the same time; null = a single one that looks at everything.</param>
    internal async Task<string?> ExploreAsync(
        string jobId, JobCreated job, string directory, string? worker, IReadOnlyList<string>? focuses, string? repoMap, CancellationToken ct)
    {
        if (explorer is null || _swarm is null || worker is null && focuses is null)
            return null;
        using var role = Budget.FreeCallScope.EnterRole(Budget.FreeCallRoles.Plan);
        try
        {
            var handoff = focuses is null
                ? await explorer.ExploreAsync(jobId, job, directory, worker!, repoMap, ct).ConfigureAwait(false)
                : await _swarm.ExploreAsync(jobId, job, directory, worker, focuses, repoMap, ct).ConfigureAwait(false);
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
        using var role = Budget.FreeCallScope.EnterRole(Budget.FreeCallRoles.Plan);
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
