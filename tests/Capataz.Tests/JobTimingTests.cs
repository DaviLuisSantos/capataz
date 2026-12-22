using Capataz.Core;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Stats;

namespace Capataz.Tests;

public class JobTimingTests
{
    private static readonly DateTimeOffset Start = UsageEnv.Utc(2026, 1, 1);

    private static TaskEvent At(int seconds, string type) =>
        new(seconds, "job", seconds, type, Start.AddSeconds(seconds), JsonSerializer.SerializeToElement(new { }), "job");

    [Fact]
    public void Phases_are_measured_between_their_marker_events()
    {
        var report = JobTiming.Compute(
        [
            At(0, JobEventTypes.JobCreated),
            At(2, JobEventTypes.PlanRequested),
            At(40, JobEventTypes.PlanCreated),
            At(100, JobEventTypes.IntegrationStarted),
            At(101, JobEventTypes.IntegrationMerged),
            At(101, JobEventTypes.JobVerifyStarted),
            At(131, JobEventTypes.JobVerifyFinished),
            At(133, JobEventTypes.JobCompleted),
        ]);

        var ms = report.Phases.ToDictionary(p => p.Phase, p => p.Ms);
        Assert.Equal(2000, ms["prepare"]);
        Assert.Equal(38000, ms["plan"]);
        Assert.Equal(60000, ms["workers"]);
        Assert.Equal(1000, ms["merge"]);
        Assert.Equal(30000, ms["verify"]);
        Assert.Equal(133000, report.TotalMs);
    }

    [Fact]
    public void Two_verify_runs_are_summed_and_counted()
    {
        var report = JobTiming.Compute(
        [
            At(0, JobEventTypes.JobCreated),
            At(10, JobEventTypes.JobVerifyStarted),
            At(20, JobEventTypes.JobVerifyFinished),
            At(30, JobEventTypes.JobVerifyStarted),
            At(45, JobEventTypes.JobVerifyFinished),
            At(46, JobEventTypes.JobCompleted),
        ]);

        var verify = Assert.Single(report.Phases, p => p.Phase == "verify");
        Assert.Equal(25000, verify.Ms);
        Assert.Equal(2, verify.Count);
    }

    [Fact]
    public void Each_worktree_is_measured_from_the_schedule_of_its_own_task()
    {
        static TaskEvent Scheduled(int second, string task) => At(second, JobEventTypes.SubtaskScheduled) with
        {
            Payload = JsonSerializer.SerializeToElement(new SubtaskScheduled(task, task, "fake", "b", []), CapatazJson.Options),
        };

        var report = JobTiming.Compute(
        [
            At(0, JobEventTypes.JobCreated),
            Scheduled(1, "a"),
            Scheduled(2, "b"),
            At(4, EventTypes.WorktreeCreated) with { TaskId = "b" },
            At(6, EventTypes.WorktreeCreated) with { TaskId = "a" },
        ]);

        Assert.Equal(new PhaseTiming("worktree", 7000, 2), Assert.Single(report.Phases, p => p.Phase == "worktree"));
    }

    [Fact]
    public void A_job_without_terminal_event_reports_what_it_has()
    {
        var report = JobTiming.Compute(
        [
            At(0, JobEventTypes.JobCreated),
            At(2, JobEventTypes.PlanRequested),
            At(9, JobEventTypes.PlanCreated),
        ]);

        Assert.Equal(9000, report.TotalMs);
        Assert.DoesNotContain(report.Phases, p => p.Phase == "tail");
    }
}
