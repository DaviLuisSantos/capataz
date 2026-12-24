using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>What <see cref="SwarmOptions.Mode"/> does to the plan of a job. Nothing here fails the job.</summary>
internal sealed class SwarmPlanner(IRouteSignals? signals, IOptions<CapatazOptions> options, ILogger logger)
{
    private readonly GitClient _git = new();

    /// <summary>
    /// The mode of the job: what the request says, else the configuration. Off for what is not a change split by files, and for a
    /// paired run that does not ask for it, which would mix the arms.
    /// </summary>
    internal string ModeOf(JobCreated job) =>
        job.Question || job.Chat || job.Race is > 1 || JobKinds.Normalize(job.Kind) != JobKinds.Code ? SwarmModes.Off
            : SwarmModes.Normalize(job.Swarm ?? (job.Paired is null ? options.Value.Swarm.Mode : null));

    /// <summary>Null when the mode is off.</summary>
    internal async Task<CouplingMap?> CouplingAsync(JobCreated job, CancellationToken ct)
    {
        if (ModeOf(job) == SwarmModes.Off)
            return null;
        try
        {
            return await CouplingMap.BuildAsync(_git, job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read which files of {Repo} change together", job.RepoPath);
            return CouplingMap.Empty;
        }
    }

    /// <summary>The plan to run, the dependencies added to it, those of <paramref name="added"/> first, and the decision; null when nothing was decided.</summary>
    internal async Task<(Plan Plan, IReadOnlyList<AddedDependency> Added, SwarmDecided? Decision)> ShapeAsync(
        JobCreated job, Plan plan, IReadOnlyList<AddedDependency> added, CancellationToken ct)
    {
        if (plan.Subtasks.Count < 2 || await CouplingAsync(job, ct).ConfigureAwait(false) is not { } coupling)
            return (plan, added, null);
        var (ordered, coupled) = PartitionCheck.Order(plan, coupling);
        var o = options.Value;
        var slots = ConcurrencyPlanner.Decide(
            o.MaxConcurrency, o.AutoConcurrency, ConcurrencyPlanner.AvailableMemoryBytes(), o.ConcurrencyReserveMb, o.ConcurrencyPerWorkerMb);
        var (shaped, decision) = SwarmGate.Decide(ordered, ModeOf(job), await DurationsAsync(job, ct).ConfigureAwait(false), slots,
            !string.IsNullOrWhiteSpace(job.TestCommand), o.Swarm);
        return (shaped, [.. added, .. coupled], decision);
    }

    /// <summary>The usual duration of a change by worker, in this repository when it has any.</summary>
    private async Task<IReadOnlyDictionary<string, long>> DurationsAsync(JobCreated job, CancellationToken ct)
    {
        var durations = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (signals is not null)
                foreach (var h in (await signals.GetAsync(job.RepoPath, ct).ConfigureAwait(false)).History
                    .Where(h => !h.Question && h.MedianDurationMs > 0).OrderBy(h => h.ThisRepo))
                    durations[h.Worker] = h.MedianDurationMs;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read how long the workers take in {Repo}", job.RepoPath);
        }
        return durations;
    }
}
