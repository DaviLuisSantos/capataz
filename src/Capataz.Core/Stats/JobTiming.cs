using Capataz.Core.Events;

namespace Capataz.Core.Stats;

/// <summary>Time spent in one phase of a job; <see cref="Count"/> is how many intervals were added up.</summary>
public sealed record PhaseTiming(string Phase, long Ms, int Count);

/// <summary>Where the time of a job went. Phases may overlap, so they do not add up to <see cref="TotalMs"/>.</summary>
public sealed record TimingReport(long TotalMs, IReadOnlyList<PhaseTiming> Phases);

/// <summary>Measures the phases of a job between their marker events.</summary>
public static class JobTiming
{
    public static TimingReport Compute(IReadOnlyList<TaskEvent> events)
    {
        if (events.Count == 0)
            return new TimingReport(0, []);

        var phases = new List<PhaseTiming>();
        var terminal = -1;
        for (var i = events.Count - 1; i >= 0 && terminal < 0; i--)
            if (JobEventTypes.IsTerminal(events[i].Type))
                terminal = i;

        var accepted = First(JobEventTypes.JobAccepted, JobEventTypes.JobCreated);
        var planRequested = First(JobEventTypes.PlanRequested);
        var planCreated = First(JobEventTypes.PlanCreated);

        Single("prepare", accepted, planRequested ?? planCreated);
        Single("plan", planRequested, planCreated);
        Worktrees();
        Single("workers", planCreated, First(JobEventTypes.IntegrationStarted));
        Paired("merge", JobEventTypes.IntegrationStarted, JobEventTypes.IntegrationMerged);
        Paired("verify", JobEventTypes.JobVerifyStarted, JobEventTypes.JobVerifyFinished);
        Paired("repair", JobEventTypes.RepairStarted, JobEventTypes.RepairFinished);
        Paired("critic", JobEventTypes.CriticStarted, JobEventTypes.CriticFinished);
        Paired("check", JobEventTypes.CheckStarted, JobEventTypes.CheckFinished);
        Paired("visual", JobEventTypes.VisualStarted, JobEventTypes.VisualFinished);
        Paired("text", JobEventTypes.TextStarted, JobEventTypes.TextFinished);

        var repro = events.Where(e => e.Type == JobEventTypes.JobRepro)
            .Select(e => e.GetPayload<ReproChecked>().ElapsedMs)
            .OfType<long>()
            .ToList();
        if (repro.Count > 0)
            phases.Add(new PhaseTiming("repro", repro.Sum(), repro.Count));

        if (terminal > 0)
            Single("tail", events[terminal - 1], events[terminal]);

        var end = events[terminal >= 0 ? terminal : events.Count - 1];
        return new TimingReport(Elapsed(events[0], end), phases);

        TaskEvent? First(params string[] types) => events.FirstOrDefault(e => types.Contains(e.Type));

        void Single(string phase, TaskEvent? from, TaskEvent? to)
        {
            if (from is not null && to is not null)
                phases.Add(new PhaseTiming(phase, Elapsed(from, to), 1));
        }

        // From the subtask's place in the queue to its worktree ready: the wait for a free worker is in it. Subtasks run in
        // parallel, so each end is matched to the start of its own task.
        void Worktrees()
        {
            var open = new Dictionary<string, TaskEvent>(StringComparer.Ordinal);
            long ms = 0;
            var count = 0;
            foreach (var e in events)
            {
                if (e.Type == JobEventTypes.SubtaskScheduled)
                    open[e.GetPayload<SubtaskScheduled>().TaskId] = e;
                else if (e.Type == EventTypes.WorktreeCreated && open.Remove(e.TaskId, out var start))
                {
                    ms += Elapsed(start, e);
                    count++;
                }
            }
            if (count > 0)
                phases.Add(new PhaseTiming("worktree", ms, count));
        }

        // Starts are matched in order; a start without its end is left out.
        void Paired(string phase, string startType, string endType)
        {
            var open = new Queue<TaskEvent>();
            long ms = 0;
            var count = 0;
            foreach (var e in events)
            {
                if (e.Type == startType)
                    open.Enqueue(e);
                else if (e.Type == endType && open.TryDequeue(out var start))
                {
                    ms += Elapsed(start, e);
                    count++;
                }
            }
            if (count > 0)
                phases.Add(new PhaseTiming(phase, ms, count));
        }
    }

    private static long Elapsed(TaskEvent from, TaskEvent to) =>
        (long)(to.OccurredAt - from.OccurredAt).TotalMilliseconds;
}
