using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Stats;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class ResilienceStatsTests
{
    private static TaskEvent E<T>(string type, T payload, string task, string job = "job") => new(
        1, task, 1, type, UsageEnv.Utc(2026, 12, 30), JsonSerializer.SerializeToElement(payload, CapatazJson.Options), job);

    private static TaskEvent Shrunk(string job, string part) => E(JobEventTypes.PlanAmended, new PlanAmendment(1, AmendmentTriggers.Shrink,
        [new Subtask(part, part, part, [part + ".cs"], [], "done", "x")], [], ["A"], "timeout"), job, job);

    [Fact]
    public void Counts_what_each_guard_did_and_what_came_of_it()
    {
        WorkerNudged Nudge(string rule) => new(rule, "", true);
        var events = new[]
        {
            // The first task changes something after two notices; the second one never does.
            E(EventTypes.WorkerNudged, Nudge(NudgeRules.NoChanges), "t1"), E(EventTypes.WorkerNudged, Nudge(NudgeRules.NoChanges), "t1"),
            E(EventTypes.WorkerNudged, Nudge(NudgeRules.NoChanges), "t2"), E(EventTypes.WorkerNudged, Nudge(NudgeRules.Monologue), "t2"),
            E(EventTypes.ChangesCommitted, new ChangesCommitted("c", ["a"]), "t1"), E(EventTypes.ChangesCommitted, new ChangesCommitted("d", ["a"]), "t1"),
            E(EventTypes.WorkerFinished, new WorkerFinished(0, null, 1, false, false, null, ApiCalls: new ApiCallMetrics(5, Errors: 2, Stalls: 2)), "t1"),
            Shrunk("ok", "B"), Shrunk("partial", "C"), Shrunk("failed", "D"),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["B"], [], "b", "c"), "ok", "ok"),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "b", "c", Missing: ["C"]), "partial", "partial"),
        };

        Assert.Equal(new ResilienceStats(SentBack: 2, NoChangesAvoided: 1, LoopNudges: 1, Shrinks: 3, ShrinksDelivered: 1, StreamStalls: 2),
            ResilienceStats.Compute(events));
        Assert.Null(ResilienceStats.Compute([]));
    }
}
