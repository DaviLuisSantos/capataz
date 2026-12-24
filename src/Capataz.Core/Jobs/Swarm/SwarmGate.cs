using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>Decides whether the subtasks of a plan run at the same time, and how many of them.</summary>
public static class SwarmGate
{
    /// <summary>With fewer subtasks, the time of the integration takes what the split gains.</summary>
    private const int MinSubtasks = 3;

    /// <param name="durations">How long a change of each worker usually takes; without any, every subtask counts the same.</param>
    /// <param name="slots">How many workers this machine runs at the same time; the same one can take several subtasks.</param>
    /// <param name="tested">The job has a test command: nothing else says that the parts work together.</param>
    /// <returns>The plan to run, in sequence when it is not split, and the decision.</returns>
    public static (Plan Plan, SwarmDecided Decision) Decide(
        Plan plan, string mode, IReadOnlyDictionary<string, long> durations, int slots, bool tested, SwarmOptions options)
    {
        var usual = durations.Count == 0 ? 1 : durations.Values.Average();
        var (work, chain) = PlanWork.Of(plan, s => durations.TryGetValue(s.Worker, out var ms) ? ms : usual);
        var speedup = chain > 0 ? work / chain : 1;
        var refusal = mode != SwarmModes.Auto ? null
            : plan.Subtasks.Count < MinSubtasks ? SwarmReasons.FewSubtasks
            : !tested ? SwarmReasons.NoTests
            : slots < 2 ? SwarmReasons.OneWorker
            : speedup < options.MinSpeedup ? SwarmReasons.LowSpeedup
            : null;
        var parallel = refusal is null ? Math.Clamp((int)Math.Ceiling(Math.Round(speedup, 6)), 1, Math.Max(1, options.MaxImplementers)) : 1;
        return (refusal is null ? plan : InSequence(plan),
            new SwarmDecided(mode, refusal is null, refusal ?? SwarmReasons.Split, Math.Round(speedup, 2), parallel, plan.Subtasks.Count));
    }

    /// <summary>
    /// Each subtask waits for the one before it, so it starts from the work of all of them. The workers stay as the lead chose:
    /// they were picked by the difficulty of each part.
    /// </summary>
    private static Plan InSequence(Plan plan)
    {
        var left = plan.Subtasks.ToList();
        var ordered = new List<Subtask>();
        while (left.Count > 0)
        {
            var next = left.First(s => s.DependsOn.All(d => ordered.Any(o => o.Id == d)));
            left.Remove(next);
            ordered.Add(ordered.Count == 0 || next.DependsOn.Contains(ordered[^1].Id) ? next
                : next with { DependsOn = [.. next.DependsOn, ordered[^1].Id] });
        }
        return plan with { Subtasks = ordered };
    }
}
