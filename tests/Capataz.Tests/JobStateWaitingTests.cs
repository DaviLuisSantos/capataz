using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Contracts;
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
    public void A_subtask_waits_until_it_is_scheduled_again()
    {
        var dispatched = Event(2, JobEventTypes.PlanEarlyDispatched,
            new EarlySubtaskDispatched(1, new Subtask("a", "A", "do a", [], [], "done", "codex"), 0));
        var waiting = Event(3, JobEventTypes.SubtaskWaiting,
            new SubtaskWaiting("a", "codex", "usage limit reached", Start.AddHours(2)));
        var scheduled = Event(4, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("a", "task", "claude", "branch", [], ContinuesFrom: "codex"));

        var waited = JobProjection.Fold([Created(), dispatched, waiting], Start).Subtasks.Single();
        var resumed = JobProjection.Fold([Created(), dispatched, waiting, scheduled], Start).Subtasks.Single();

        Assert.Equal(new SubtaskWait("codex", "usage limit reached", Start.AddHours(2)), waited.Waiting);
        Assert.Null(resumed.Waiting);
        Assert.Equal("codex", resumed.ContinuesFrom);
    }

    [Fact]
    public void A_subtask_that_waits_after_a_failed_attempt_is_not_over()
    {
        var dispatched = Event(2, JobEventTypes.PlanEarlyDispatched,
            new EarlySubtaskDispatched(1, new Subtask("a", "A", "do a", [], [], "done", "codex"), 0));
        var stopped = Event(3, JobEventTypes.SubtaskSkipped, new SubtaskSkipped("a", "out of quota"));
        var waiting = Event(4, JobEventTypes.SubtaskWaiting,
            new SubtaskWaiting("a", "codex", "usage limit reached", Start.AddHours(2)));

        var waited = JobProjection.Fold([Created(), dispatched, stopped, waiting], Start).Subtasks.Single();

        Assert.Equal(SubtaskStatus.Pending, waited.Status);
        Assert.Null(waited.Reason);
        Assert.NotNull(waited.Waiting);
    }

    [Fact]
    public void A_resumed_job_forgets_the_wait_and_the_worker_a_subtask_continued()
    {
        var dispatched = Event(2, JobEventTypes.PlanEarlyDispatched,
            new EarlySubtaskDispatched(1, new Subtask("a", "A", "do a", [], [], "done", "codex"), 0));
        var scheduled = Event(3, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("a", "task", "claude", "branch", [], ContinuesFrom: "codex"));
        var waiting = Event(4, JobEventTypes.SubtaskWaiting,
            new SubtaskWaiting("a", "claude", "usage limit reached", Start.AddHours(2)));
        var stopped = Event(5, JobEventTypes.JobFailed, new JobFailed(JobRunner.ShutdownReason, []));
        var resumed = Event(6, JobEventTypes.JobResumed, new JobResumed([]));

        var before = JobProjection.Fold([Created(), dispatched, scheduled, waiting, stopped], Start).Subtasks.Single();
        var after = JobProjection.Fold([Created(), dispatched, scheduled, waiting, stopped, resumed], Start).Subtasks.Single();

        Assert.NotNull(before.Waiting);
        Assert.Equal("codex", before.ContinuesFrom);
        Assert.Null(after.Waiting);
        Assert.Null(after.ContinuesFrom);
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
