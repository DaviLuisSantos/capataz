using System.Globalization;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Executes the saved plan of a planned job.</summary>
internal sealed class JobPlanExecutor(IEventStore store, WorktreeManager worktrees, IWorkerCatalog catalog, JobRunnerHost host)
{
    /// <summary>
    /// Executes the saved plan of a <see cref="JobStatus.Planned"/> job without calling the lead again. Each entry of
    /// <paramref name="workers"/> (subtask id to worker) whose subtask is in the plan and whose worker the catalog knows
    /// replaces the planned worker; the others are ignored. The swaps applied are recorded in job.plan.approved.
    /// </summary>
    internal async Task<JobExecutePlanResult> ExecutePlanAsync(
        string jobId, IReadOnlyDictionary<string, string>? workers, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (!JobQueries.IsJobStream(events))
            return new JobExecutePlanResult(JobExecutePlanStatus.NotFound);
        if (host.IsRunning(jobId))
            return new JobExecutePlanResult(JobExecutePlanStatus.AlreadyRunning);

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        if (state.Status != JobStatus.Planned || state.Plan is null || JobQueries.CreatedEvent(events) is not { } createdEvent)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                "Only a job whose plan is ready can be executed.");
        if (!Directory.Exists(state.RepoPath)
            || await worktrees.GetRepositoryRootAsync(state.RepoPath, ct).ConfigureAwait(false) is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                $"'{state.RepoPath}' is no longer a git repository.");
        if (await worktrees.ResolveCommitAsync(state.RepoPath, state.BaseCommit, ct).ConfigureAwait(false) is null)
            return new JobExecutePlanResult(JobExecutePlanStatus.NotPlanned,
                $"Base commit '{state.BaseCommit}' no longer exists in '{state.RepoPath}'.");

        var swaps = ValidSwaps(state.Plan, workers);
        var plan = swaps is null ? state.Plan : WithWorkers(state.Plan, swaps);
        await store.AppendAsync(jobId, JobEventTypes.PlanApproved, new PlanApproved(swaps),
            new EventScope(jobId, null), CancellationToken.None).ConfigureAwait(false);
        var created = createdEvent.GetPayload<JobCreated>() with { PlanOnly = false };
        host.Start(jobId, created, new JobResume(plan, []));
        return new JobExecutePlanResult(JobExecutePlanStatus.Started);
    }

    /// <summary>
    /// The swaps of <paramref name="workers"/> that apply to <paramref name="plan"/>: a subtask of the plan and a worker
    /// the catalog knows (under its catalog name), and a worker other than the planned one. Null when none applies.
    /// </summary>
    private Dictionary<string, string>? ValidSwaps(Plan plan, IReadOnlyDictionary<string, string>? workers)
    {
        if (workers is not { Count: > 0 })
            return null;
        var swaps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (subtaskId, name) in workers)
        {
            if (string.IsNullOrWhiteSpace(subtaskId) || string.IsNullOrWhiteSpace(name))
                continue;
            var subtask = plan.Subtasks.FirstOrDefault(s => s.Id == subtaskId.Trim());
            var known = catalog.Named.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (subtask is null || known is null || string.Equals(subtask.Worker, known.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            swaps[subtask.Id] = known.Name;
        }
        return swaps.Count > 0 ? swaps : null;
    }

    internal static Plan WithWorkers(Plan plan, IReadOnlyDictionary<string, string> swaps) =>
        plan with
        {
            Subtasks = [.. plan.Subtasks.Select(s => swaps.TryGetValue(s.Id, out var worker) ? s with { Worker = worker } : s)],
        };

}
