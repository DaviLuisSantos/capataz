using Capataz.Core.Contracts;
using Capataz.Core.Persistence;

namespace Capataz.Core.Events;

/// <summary>The plan of a job as it stands: the last <c>plan.created</c> and every <c>plan.amended</c> after it.</summary>
public static class EffectivePlan
{
    /// <summary>Null when the events have no plan.</summary>
    public static Plan? From(IEnumerable<TaskEvent> events)
    {
        Plan? plan = null;
        foreach (var e in events)
        {
            if (e.Type == JobEventTypes.PlanCreated)
                plan = e.GetPayload<PlanCreated>().Plan;
            else if (e.Type == JobEventTypes.PlanAmended && plan is not null)
                plan = PlanAmender.Apply(plan, e.GetPayload<PlanAmendment>());
        }
        return plan;
    }

    /// <summary>The calls to a lead an event records: those of a plan, of a refused one or of a change to it.</summary>
    public static IReadOnlyList<LeadUsage> LeadCalls(TaskEvent e) => e.Type switch
    {
        JobEventTypes.PlanCreated => e.GetPayload<PlanCreated>().Attempts ?? [],
        JobEventTypes.PlanRejected => e.GetPayload<PlanRejected>().Attempts ?? [],
        JobEventTypes.PlanAmended => e.GetPayload<PlanAmendment>().Usage is { } usage ? [usage] : [],
        JobEventTypes.SubtaskBlocked => e.GetPayload<SubtaskBlocked>().Usage is { } usage ? [usage] : [],
        _ => [],
    };
}
