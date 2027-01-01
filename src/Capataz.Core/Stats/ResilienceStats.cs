using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Workers;

namespace Capataz.Core.Stats;

/// <summary>What the guards against runs that stop, turn in circles or hang did in the period.</summary>
/// <param name="SentBack">Runs that ended without changing any file and were sent back to finish.</param>
/// <param name="NoChangesAvoided">Those of them that then changed something.</param>
/// <param name="LoopNudges">Notices to workers that repeated an edit or talked without acting.</param>
/// <param name="Shrinks">Subtasks that failed for good and gave their place to smaller ones.</param>
/// <param name="ShrinksDelivered">Those of them whose smaller ones were all delivered, in a job that completed.</param>
/// <param name="StreamStalls">Answers of free models cut because they went silent.</param>
public sealed record ResilienceStats(
    int SentBack, int NoChangesAvoided, int LoopNudges, int Shrinks, int ShrinksDelivered, int StreamStalls)
{
    /// <summary>The events it reads.</summary>
    internal static readonly string[] Types =
        [EventTypes.WorkerNudged, EventTypes.ChangesCommitted, EventTypes.WorkerFinished, JobEventTypes.PlanAmended, JobEventTypes.JobCompleted];

    /// <summary>Null when there was nothing to count.</summary>
    /// <param name="events">In the order they happened.</param>
    public static ResilienceStats? Compute(IEnumerable<TaskEvent> events)
    {
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        var sentBack = new HashSet<string>(StringComparer.Ordinal);
        var shrunk = new List<(string Job, IReadOnlyList<string> Parts)>();
        // Of each job, what its last delivery left out.
        var delivered = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        int avoided = 0, loops = 0, stalls = 0;
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case EventTypes.WorkerNudged:
                    var rule = e.GetPayload<WorkerNudged>().Rule;
                    if (rule == NudgeRules.NoChanges)
                    {
                        sentBack.Add(e.TaskId);
                        waiting.Add(e.TaskId);
                    }
                    else if (rule is NudgeRules.EditThrash or NudgeRules.Monologue)
                    {
                        loops++;
                    }
                    break;
                case EventTypes.ChangesCommitted when waiting.Remove(e.TaskId):
                    avoided++;
                    break;
                case EventTypes.WorkerFinished:
                    stalls += e.GetPayload<WorkerFinished>().ApiCalls?.Stalls ?? 0;
                    break;
                case JobEventTypes.PlanAmended when e.JobId is { } job
                    && e.GetPayload<PlanAmendment>() is { Trigger: AmendmentTriggers.Shrink } amendment:
                    shrunk.Add((job, [.. amendment.Added.Select(s => s.Id)]));
                    break;
                case JobEventTypes.JobCompleted when e.JobId is { } job:
                    delivered[job] = e.GetPayload<JobCompleted>().Missing ?? [];
                    break;
            }
        }
        var useful = shrunk.Count(s => delivered.TryGetValue(s.Job, out var missing) && !s.Parts.Any(missing.Contains));
        return sentBack.Count + loops + shrunk.Count + stalls == 0
            ? null
            : new ResilienceStats(sentBack.Count, avoided, loops, shrunk.Count, useful, stalls);
    }
}
