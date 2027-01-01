using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Takes the plan of an earlier identical job instead of asking the lead.</summary>
internal sealed class PlanReuser(
    JobEventLog eventLog, IEventStore store, SwarmPlanner swarm, IOptions<CapatazOptions> options, ILogger logger)
{
    /// <summary>
    /// The plan of an earlier job with the same <paramref name="key"/> (see <see cref="PlanCache"/>), written again as
    /// this job's plan.created with <see cref="PlanCreated.ReusedFrom"/> and no lead attempts; null when reuse is off,
    /// there is none, it no longer validates against the workers or the lookup fails (only logged).
    /// </summary>
    internal async Task<Plan?> ReusedPlanAsync(
        string jobId, JobCreated job, string key, Task<(IReadOnlyList<string> Workers, string? Signals)> workersTask,
        KindDefinition kind, CancellationToken ct)
    {
        var o = options.Value.Lead;
        // The rounds of a paired set repeat the request on purpose: each one measures a plan of its own.
        if (!o.ReusePlans || job.Paired is not null)
            return null;
        try
        {
            var from = DateTimeOffset.UtcNow.AddDays(-Math.Max(0, o.ReusePlanDays));
            var found = await PlanCache.FindAsync(store, key, jobId, from, ct).ConfigureAwait(false);
            if (found is not { } hit)
                return null;
            var (source, sourceJob) = hit;
            var (workers, _) = await workersTask.ConfigureAwait(false);
            var sourceEvents = await store.ReadJobAsync(sourceJob, 0, ct).ConfigureAwait(false);
            var sourceState = JobProjection.Fold(sourceEvents, DateTimeOffset.UtcNow);
            var validation = PlanValidator.Validate(source.Plan, workers, job.Prompt, p => File.Exists(Path.Combine(sourceState.RepoPath, p)), kind,
                exclusive: ExclusiveResources.Of(job.RepoPath));
            if (!validation.IsValid || validation.Plan is not { } valid)
                return null;
            var (plan, added, decision) = await swarm.ShapeAsync(job, valid, validation.AddedDependencies, ct).ConfigureAwait(false);
            await eventLog.AppendAsync(jobId, JobEventTypes.PlanCreated,
                new PlanCreated(1, plan, added, [], key, sourceJob, WebResearch: source.WebResearch)).ConfigureAwait(false);
            if (decision is not null)
                await eventLog.AppendAsync(jobId, JobEventTypes.SwarmDecided, decision).ConfigureAwait(false);
            return plan;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Job {JobId}: could not look for a plan to reuse", jobId);
            return null;
        }
    }
}
