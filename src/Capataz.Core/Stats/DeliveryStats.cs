using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;

namespace Capataz.Core.Stats;

/// <summary>One number among the jobs a person found right, and among those found wrong or partly right: it says something of the quality only when the two differ.</summary>
/// <param name="Metric">See <see cref="DeliveryMetrics"/>.</param>
public sealed record MetricCheck(string Metric, double Right, double Wrong);

public static class DeliveryMetrics { public const string FirstTry = "firstTry", Helped = "helped", Repairs = "repairs", Minutes = "minutes"; }

/// <summary>
/// How the change jobs that ended in the period got there. Questions, chats, git syncs, plans not executed, experiments and
/// cancelled jobs are left out. What each number means and how far to trust it: <c>docs/metrics.md</c>.
/// </summary>
/// <param name="FirstTry">Delivered whole with nothing redone.</param>
/// <param name="Helped">Jobs in which the caller (a person or an AI client) had to step in.</param>
/// <param name="Repairs">Repair attempts of all of them.</param>
/// <param name="MedianMinutes">From the request to the end, waits included.</param>
/// <param name="ReviewedRight">How many a person reviewed as correct.</param>
/// <param name="ReviewedWrong">How many a person reviewed as wrong or partial.</param>
/// <param name="Checks">Null until there is a job of each kind.</param>
public sealed record DeliveryStats(
    int Jobs, int FirstTry, int Helped, int Repairs, double MedianMinutes,
    int ReviewedRight, int ReviewedWrong, IReadOnlyList<MetricCheck>? Checks)
{
    /// <summary>The events it reads.</summary>
    internal static readonly string[] Types =
    [
        JobEventTypes.JobCreated, JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled,
        JobEventTypes.JobResumed, JobEventTypes.RepairStarted, EventTypes.WarmRepairStarted, JobEventTypes.PlanAmended,
        JobEventTypes.SubtaskRetryRequested, JobEventTypes.SubtaskSteered, JobEventTypes.PlanEdited,
        JobEventTypes.WorkerQuestionAnswered, JobEventTypes.JobReviewed,
    ];

    private sealed class Job
    {
        public JobCreated? Created;
        public DateTimeOffset Start, End;
        public bool Ended, Delivered, PlanOnly, Redone, Helped;
        /// <summary>It stopped for no fault of its own: the server went down, or it was paused.</summary>
        public bool Suspended;
        public int Repairs;
        public string? Verdict;

        public bool FirstTry => Delivered && !Redone && Repairs == 0 && Created!.EscalatedFrom is null;
        public double Minutes => (End - Start).TotalMinutes;
    }

    /// <summary>Null when no change job ended in the period.</summary>
    /// <param name="events">In the order they happened, from before the period: a job counts only when its creation is here.</param>
    public static DeliveryStats? Compute(IEnumerable<TaskEvent> events, DateTimeOffset from)
    {
        var jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            var id = e.JobId ?? e.TaskId;
            if (!jobs.TryGetValue(id, out var job))
                jobs[id] = job = new Job();
            switch (e.Type)
            {
                case JobEventTypes.JobCreated:
                    (job.Created, job.Start) = (e.GetPayload<JobCreated>(), e.OccurredAt);
                    break;
                case JobEventTypes.JobCompleted:
                    var completed = e.GetPayload<JobCompleted>();
                    (job.Ended, job.End, job.PlanOnly) = (true, e.OccurredAt, completed.PlanOnly);
                    (job.Delivered, job.Suspended) = (completed.Missing is not { Count: > 0 }, false);
                    break;
                case JobEventTypes.JobFailed:
                    (job.Ended, job.End, job.PlanOnly, job.Delivered) = (true, e.OccurredAt, false, false);
                    job.Suspended = e.GetPayload<JobFailed>().Reason
                        is JobRunner.ShutdownReason or JobService.PreparingInterruptedReason or CapatazInitializer.InterruptedReason;
                    break;
                case JobEventTypes.JobCancelled:
                    (job.Ended, job.Suspended) = (false, e.GetPayload<JobCancelled>().Paused);
                    break;
                case JobEventTypes.JobResumed:
                    if (!job.Suspended)
                        job.Redone = job.Helped = true;
                    (job.Ended, job.Suspended) = (false, false);
                    break;
                case JobEventTypes.RepairStarted or EventTypes.WarmRepairStarted:
                    job.Repairs++;
                    break;
                case JobEventTypes.PlanAmended:
                    job.Redone |= e.GetPayload<PlanAmendment>().Trigger == AmendmentTriggers.Shrink;
                    break;
                case JobEventTypes.SubtaskRetryRequested:
                    job.Redone = job.Helped = true;
                    break;
                case JobEventTypes.SubtaskSteered or JobEventTypes.PlanEdited:
                    job.Helped = true;
                    break;
                case JobEventTypes.WorkerQuestionAnswered:
                    job.Helped |= e.GetPayload<WorkerQuestionAnswered>().Answer is not null;
                    break;
                case JobEventTypes.JobReviewed:
                    job.Verdict = e.GetPayload<JobReviewed>().Verdict;
                    break;
            }
        }

        // One the server interrupted and nobody resumed says nothing of how it would have ended.
        var ended = jobs.Values.Where(j => j is { Ended: true, Suspended: false, PlanOnly: false }
            && j.End >= from
            && j.Created is { Question: false, Chat: false, GitSync: null, Paired: null }).ToList();
        if (ended.Count == 0)
            return null;

        var right = ended.Where(j => j.Verdict == ReviewVerdicts.Correct).ToList();
        var wrong = ended.Where(j => j.Verdict is ReviewVerdicts.Wrong or ReviewVerdicts.Partial).ToList();
        MetricCheck Check(string metric, Func<List<Job>, double> value) => new(metric, value(right), value(wrong));
        return new DeliveryStats(
            ended.Count, ended.Count(j => j.FirstTry), ended.Count(j => j.Helped), ended.Sum(j => j.Repairs), MedianOf(ended),
            right.Count, wrong.Count,
            right.Count == 0 || wrong.Count == 0 ? null :
            [
                Check(DeliveryMetrics.FirstTry, l => (double)l.Count(j => j.FirstTry) / l.Count),
                Check(DeliveryMetrics.Helped, l => (double)l.Count(j => j.Helped) / l.Count),
                Check(DeliveryMetrics.Repairs, l => l.Average(j => j.Repairs)),
                Check(DeliveryMetrics.Minutes, MedianOf),
            ]);
    }

    private static double MedianOf(List<Job> jobs)
    {
        var sorted = jobs.Select(j => j.Minutes).Order().ToList();
        return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
    }
}
