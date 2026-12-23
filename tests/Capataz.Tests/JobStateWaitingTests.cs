using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class JobStateWaitingTests
{
    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 12, 23);

    private static TaskEvent Event(int id, string type, object payload) =>
        new(id, "job", id, type, Start.AddSeconds(id),
            JsonSerializer.SerializeToElement(payload, payload.GetType(), CapatazJson.Options), JobId: "job");

    private static TaskEvent Created() => Event(1, JobEventTypes.JobCreated,
        new JobCreated("repo", "fix it", null, null, [], "HEAD", "abc", false));

    private static TaskEvent Waiting() => Event(2, JobEventTypes.PlanWaiting,
        new PlanWaiting("claude", "usage limit reached", Start.AddHours(2)));

    [Fact]
    public void A_job_waits_until_it_asks_for_a_plan_again_or_ends()
    {
        var waiting = JobProjection.Fold([Created(), Waiting()], Start);
        var asked = JobProjection.Fold(
            [Created(), Waiting(), Event(3, JobEventTypes.PlanRequested, new PlanRequested(2, "codex", false, null))], Start);
        var ended = JobProjection.Fold(
            [Created(), Waiting(), Event(3, JobEventTypes.JobCancelled, new JobCancelled("stop", []))], Start);

        Assert.Equal(new PlanWait("claude", "usage limit reached", Start.AddHours(2)), waiting.Waiting);
        Assert.Null(asked.Waiting);
        Assert.Null(ended.Waiting);
    }

    [Fact]
    public void The_detail_of_a_failure_is_kept()
    {
        var state = JobProjection.Fold(
            [Created(), Event(2, JobEventTypes.JobFailed, new JobFailed("needs_human", [], "needs_human", Detail: "tests still fail"))],
            Start);

        Assert.Equal("tests still fail", state.FailureDetail);
        Assert.Equal("needs_human", state.Reason);
    }
}
