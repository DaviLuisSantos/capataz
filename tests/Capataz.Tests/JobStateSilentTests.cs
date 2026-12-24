using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class JobStateSilentTests
{
    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 12, 23);

    private static TaskEvent Event(int id, string type, object payload, string? subtaskId = null) =>
        new(id, "job", id, type, Start.AddSeconds(id),
            JsonSerializer.SerializeToElement(payload, payload.GetType(), CapatazJson.Options), JobId: "job", SubtaskId: subtaskId);

    private static TaskEvent Created() => Event(1, JobEventTypes.JobCreated,
        new JobCreated("repo", "fix it", null, null, [], "HEAD", "abc", false));

    [Fact]
    public void A_silent_worker_is_marked_until_it_speaks_again_or_the_run_ends()
    {
        var dispatched = Event(2, JobEventTypes.PlanEarlyDispatched,
            new EarlySubtaskDispatched(1, new Subtask("a", "A", "do a", [], [], "done", "codex"), 0));
        var silent = Event(3, EventTypes.WorkerSilent, new WorkerSilent(Start), "a");

        SubtaskState After(params TaskEvent[] more) =>
            JobProjection.Fold([Created(), dispatched, silent, .. more], Start).Subtasks.Single();

        Assert.Equal(Start, After().SilentSince);
        Assert.Null(After(Event(4, EventTypes.WorkerResumed, new WorkerResumed(), "a")).SilentSince);
        Assert.Null(After(Event(4, EventTypes.TaskFailed, new TaskFailed("boom"), "a")).SilentSince);
        Assert.Null(After(Event(4, JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("a", "task", "claude", "branch", []), "a")).SilentSince);
    }

    [Fact]
    public void Blocking_findings_of_a_completed_job_count_until_a_repair_fixes_them()
    {
        var review = Event(2, JobEventTypes.CriticFinished, new CriticFinished(new CriticReview(false, "bad",
            [new CriticFinding("blocking", "a.cs", "broken"), new CriticFinding("warning", "a.cs", "style")], "claude", 1)));
        var started = Event(3, JobEventTypes.RepairStarted, new RepairStarted("integration", 1, 1, "codex", "critic_feedback"));
        var repaired = Event(4, JobEventTypes.RepairFinished,
            new RepairFinished("integration", 1, 1, true, "codex", null, null, 1, null));
        var completed = Event(5, JobEventTypes.JobCompleted, new JobCompleted(false, [], []));

        Assert.Equal(1, JobProjection.Fold([Created(), review, completed], Start).UnresolvedBlocking);
        Assert.Equal(0, JobProjection.Fold([Created(), review, started, repaired, completed], Start).UnresolvedBlocking);
        Assert.Equal(0, JobProjection.Fold([Created(), review], Start).UnresolvedBlocking);
    }
}
