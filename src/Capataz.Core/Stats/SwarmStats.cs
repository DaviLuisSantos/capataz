using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Core.Stats;

/// <summary>
/// What splitting the work gave in the jobs of the period that ran more than one subtask and ended (races and questions apart).
/// </summary>
/// <param name="Ceiling">Median of the work of the job divided by its longest chain of dependencies: the speedup it could reach.</param>
/// <param name="Speedup">
/// Median of the same work divided by the time the workers took, waits included; without the resumed jobs, whose pause would count.
/// </param>
/// <param name="Ready">Subtasks that succeeded.</param>
/// <param name="Lost">Those of them in a job that failed, so nobody received them.</param>
/// <param name="FailedAtJoin">Jobs that failed with every subtask succeeded.</param>
/// <param name="Changed">Files changed by the subtasks that declared theirs.</param>
/// <param name="OutOfScope">Those of them the subtask had not declared.</param>
/// <param name="Amended">Subtasks added to the plan while the jobs ran.</param>
/// <param name="AmendedDelivered">Those of them that succeeded in a job that completed.</param>
/// <param name="Accepted">Jobs that delivered the whole plan and were neither discarded nor reviewed as wrong.</param>
/// <param name="CostPerAccepted">The cost of all the jobs, repairs and failures included, by accepted one; null without any.</param>
public sealed record SwarmStats(
    int Jobs,
    int Subtasks,
    double? Ceiling,
    double? Speedup,
    int Ready,
    int Lost,
    int FailedAtJoin,
    int Changed,
    int OutOfScope,
    int Accepted,
    decimal? CostPerAccepted,
    int Amended = 0,
    int AmendedDelivered = 0)
{
    /// <summary>Null when no job of <paramref name="jobs"/> (the events of each one) was split.</summary>
    public static SwarmStats? Compute(IEnumerable<IReadOnlyList<TaskEvent>> jobs, DateTimeOffset now)
    {
        var ceilings = new List<double>();
        var speedups = new List<double>();
        int count = 0, subtasks = 0, ready = 0, lost = 0, atJoin = 0, changed = 0, outOfScope = 0, accepted = 0, amended = 0, useful = 0;
        var cost = 0m;
        foreach (var events in jobs)
        {
            var job = JobProjection.Fold(events, now);
            if (job.Plan is not { Subtasks.Count: > 1 } plan || job.Question || job.RaceSize is > 1
                || job.Status is not (JobStatus.Completed or JobStatus.Failed))
                continue;

            count++;
            subtasks += plan.Subtasks.Count;
            cost += job.EstimatedCostUsd;
            var done = job.Subtasks.Where(s => s.Status == SubtaskStatus.Succeeded).ToList();
            ready += done.Count;
            amended += job.Subtasks.Count(s => s.AddedBy is not null);
            useful += job.Status == JobStatus.Completed ? done.Count(s => s.AddedBy is not null) : 0;
            if (job.Status == JobStatus.Failed)
            {
                lost += done.Count;
                if (done.Count == job.Subtasks.Count)
                    atJoin++;
            }
            else if (job is { Missing.Count: 0, Discarded: false } && job.HumanReview != ReviewVerdicts.Wrong)
            {
                accepted++;
            }

            var declared = plan.Subtasks.ToDictionary(s => s.Id, s => s.Files ?? []);
            foreach (var s in job.Subtasks.Where(s => declared.GetValueOrDefault(s.Id) is { Count: > 0 }))
            {
                changed += s.Files.Count;
                outOfScope += s.Files.Count(f => !declared[s.Id].Any(d => PlanValidator.Overlaps(d, f)));
            }

            var (work, chain, elapsed) = Times(plan, events);
            if (chain > 0)
                ceilings.Add((double)work / chain);
            if (elapsed > 0 && events.All(e => e.Type != JobEventTypes.JobResumed))
                speedups.Add((double)work / elapsed);
        }
        return count == 0 ? null : new SwarmStats(count, subtasks, Median(ceilings), Median(speedups), ready, lost, atJoin,
            changed, outOfScope, accepted, accepted == 0 ? null : cost / accepted, amended, useful);
    }

    /// <summary>The work of the subtasks, their longest chain and the time from the first start to the last end, in milliseconds.</summary>
    private static (long Work, long Chain, long Elapsed) Times(Plan plan, IReadOnlyList<TaskEvent> events)
    {
        var spent = plan.Subtasks.ToDictionary(s => s.Id, _ => 0L);
        DateTimeOffset? start = null, end = null;
        foreach (var e in events)
        {
            if (e.SubtaskId is not { } id || !spent.ContainsKey(id))
                continue;
            if (e.Type == EventTypes.WorkerStarted)
                start ??= e.OccurredAt;
            else if (e.Type is EventTypes.WorkerFinished or JobEventTypes.RepairFinished)
            {
                spent[id] += e.Type == EventTypes.WorkerFinished
                    ? e.GetPayload<WorkerFinished>().DurationMs : e.GetPayload<RepairFinished>().DurationMs;
                end = e.OccurredAt;
            }
        }

        var (work, chain) = PlanWork.Of(plan, s => spent[s.Id]);
        return ((long)work, (long)chain,
            start is { } from && end is { } to ? (long)(to - from).TotalMilliseconds : 0);
    }

    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
            return null;
        values.Sort();
        var middle = values.Count / 2;
        return Math.Round(values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2, 2);
    }
}
