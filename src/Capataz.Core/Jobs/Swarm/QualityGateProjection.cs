using Capataz.Core.Contracts;
using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

public sealed record QualityGateState(string? TeamStatus, int ReviewRound, IReadOnlyDictionary<string, TaskVerdictReport> Verdicts);

public static class QualityGateProjection
{
    public static QualityGateState Fold(IEnumerable<TaskEvent> events)
    {
        string? status = null;
        var round = 0;
        var verdicts = new Dictionary<string, TaskVerdictReport>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            switch (item.Type)
            {
                case JobEventTypes.TeamCreated: status = "active"; break;
                case JobEventTypes.TaskVerdictRecorded:
                    var verdict = item.GetPayload<TaskVerdictRecorded>();
                    verdicts[verdict.SubtaskId] = verdict.Report;
                    round = verdict.ReviewRound;
                    break;
                case JobEventTypes.TeamEscalated: status = "escalated"; break;
                case JobEventTypes.TeamHalted: status = "halted"; break;
                case JobEventTypes.TeamResumed: status = "active"; break;
            }
        }
        return new(status, round, verdicts);
    }
}
