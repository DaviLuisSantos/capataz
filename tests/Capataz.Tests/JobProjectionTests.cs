using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class JobProjectionTests
{
    private const string J = "job1";
    private static readonly DateTimeOffset T0 = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static long _id;

    private static TaskEvent E(string type, object payload, int sec, string? taskId = null, string? subtaskId = null) =>
        new(++_id, taskId ?? J, (int)_id, type, T0.AddSeconds(sec),
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), J, subtaskId);

    private static TokenUsage Tok(long i, long o) => new(i, 0, 0, o, 0);

    private static TaskEvent Created(bool planOnly = false, int sec = 0) =>
        E(JobEventTypes.JobCreated,
            new JobCreated("C:/repo", "do it", "dotnet test", null, ["dsh", "codex"], "HEAD", "abc", planOnly), sec);

    private static Plan TwoSubtasks() => new([
        new Subtask("a", "A", "desc", ["a.txt"], [], "ok", "dsh"),
        new Subtask("b", "B", "desc", ["b.txt"], ["a"], "ok", "codex"),
    ]);

    private static LeadUsage Lead(long i, long o, decimal cost) => new(Tok(i, o), cost, 1000, "m", false);

    private static TaskEvent PlanCreated(Plan plan, params LeadUsage[] attempts) =>
        E(JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], attempts), 1);

    [Fact]
    public void Empty_or_wrong_first_event_throws()
    {
        Assert.Throws<InvalidOperationException>(() => JobProjection.Fold([], T0));
        Assert.Throws<InvalidOperationException>(() =>
            JobProjection.Fold([E(JobEventTypes.PlanRequested, new PlanRequested(1, "claude", false, null), 1)], T0));
    }

    [Theory]
    [InlineData("clean", false)]
    [InlineData("conflict_resolved", true)]
    [InlineData("test_repaired", true)]
    public void A_sync_keeps_the_verdict_on_the_text_unless_something_was_repaired(string reason, bool unverified)
    {
        var s = JobProjection.Fold([
            E(JobEventTypes.JobCreated, new JobCreated("C:/repo", "do it", null, null, [], "HEAD", "abc", false, Kind: "general"), 0),
            E(JobEventTypes.TextFinished, new TextFinished(new CriticReview(true, "ok", [], "gemini", 1), null, false, "c1"), 1),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "branch", "c1"), 2),
            E(JobEventTypes.JobSynced, new JobSynced("HEAD", "def", "c2", reason != "clean", false, reason), 3),
        ], T0.AddHours(1));

        Assert.Equal(("c2", unverified, unverified), (s.IntegrationCommit, s.Unverified, s.TextReview!.Unverified));
    }

    [Fact]
    public void A_question_waits_until_it_is_answered()
    {
        var asked = E(JobEventTypes.WorkerQuestionAsked, new WorkerQuestionAsked("q1", "a", "which one?"), 2, subtaskId: "a");
        var waiting = JobProjection.Fold([Created(), PlanCreated(TwoSubtasks()), asked], T0.AddHours(1));
        var answered = JobProjection.Fold([Created(), PlanCreated(TwoSubtasks()), asked,
            E(JobEventTypes.WorkerQuestionAnswered, new WorkerQuestionAnswered("q1", "a", "the first"), 3, subtaskId: "a")], T0.AddHours(1));

        Assert.True(waiting.WaitingInput);
        Assert.Equal("q1", Assert.Single(waiting.PendingQuestions).QuestionId);
        Assert.False(answered.WaitingInput);
    }

    [Fact]
    public void Updated_tests_warn_a_completed_job()
    {
        var s = JobProjection.Fold([
            Created(),
            E(JobEventTypes.TestsUpdated, new TestsUpdated("c1", ["a.cs"], "tests replaced"), 1),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, [], [], "branch", "c1"), 2),
        ], T0.AddHours(1));

        Assert.Equal(("tests replaced", "tests replaced"), (s.IntegrationWarning, s.Warning));
    }

    [Fact]
    public void The_tests_the_check_restored_are_known_until_the_version_of_the_branch_is_accepted()
    {
        var guarded = E(EventTypes.TestsGuarded, new TestsGuarded(["tests/a.cs"], []), 1);

        Assert.Equal(["tests/a.cs"], JobProjection.Fold([Created(), guarded], T0.AddHours(1)).RestoredTests);
        Assert.Empty(JobProjection.Fold(
            [Created(), guarded, E(JobEventTypes.TestsUpdated, new TestsUpdated("c1", ["tests/a.cs"], "replaced"), 2)], T0.AddHours(1)).RestoredTests);
    }

    [Fact]
    public void Plan_only_ends_planned()
    {
        var s = JobProjection.Fold([
            Created(planOnly: true),
            E(JobEventTypes.PlanRequested, new PlanRequested(1, "claude", false, null), 1),
            PlanCreated(TwoSubtasks(), Lead(100, 50, 0.25m)),
            E(JobEventTypes.JobCompleted, new JobCompleted(true, [], []), 10),
        ], T0.AddHours(1));

        Assert.Equal(JobStatus.Planned, s.Status);
        Assert.True(s.IsTerminal);
        Assert.Equal(2, s.Subtasks.Count);
        Assert.All(s.Subtasks, x => Assert.Equal(SubtaskStatus.Pending, x.Status));
        Assert.Equal(10_000, s.DurationMs);
        Assert.Equal(0.25m, s.LeadCostUsd);
        Assert.Equal(0.25m, s.EstimatedCostUsd);
    }

    [Fact]
    public void Resumed_job_is_running_again_and_keeps_only_finished_subtasks()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(100, 50, 0.25m)),
            E(EventTypes.TaskCompleted, new TaskCompleted(true), 3, "t-a", "a"),
            E(JobEventTypes.SubtaskSkipped, new SubtaskSkipped("b", "job cancelled"), 4),
            E(JobEventTypes.JobFailed, new JobFailed("interrupted", ["a"]), 5),
            E(JobEventTypes.JobResumed, new JobResumed(["a"]), 6),
        ], T0.AddMinutes(1));

        Assert.Equal(JobStatus.Running, s.Status);
        Assert.False(s.IsTerminal);
        Assert.Null(s.Reason);
        Assert.Equal(SubtaskStatus.Succeeded, s.Subtasks.Single(x => x.Id == "a").Status);
        var b = s.Subtasks.Single(x => x.Id == "b");
        Assert.Equal(SubtaskStatus.Pending, b.Status);
        Assert.Null(b.Reason);
        Assert.Equal(["a"], s.CompletedSubtasks);
    }

    [Fact]
    public void Resumed_job_without_a_plan_is_planning_again()
    {
        var s = JobProjection.Fold([
            Created(),
            E(JobEventTypes.JobFailed, new JobFailed("interrupted", []), 2),
            E(JobEventTypes.JobResumed, new JobResumed([]), 3),
        ], T0.AddMinutes(1));

        Assert.Equal(JobStatus.Planning, s.Status);
        Assert.False(s.IsTerminal);
    }

    [Fact]
    public void Plan_only_before_completion_is_still_planning()
    {
        var s = JobProjection.Fold([Created(planOnly: true), PlanCreated(TwoSubtasks(), Lead(1, 1, 0.1m))], T0.AddSeconds(5));
        Assert.Equal(JobStatus.Planning, s.Status);
        Assert.False(s.IsTerminal);
        Assert.Equal(5_000, s.DurationMs);
    }

    [Fact]
    public void Success_with_two_subtasks_and_totals()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(100, 50, 0.25m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "capataz/job-job1/a", []), 2),
            E(EventTypes.WorkerStarted, new WorkerStarted("dsh"), 3, "ta", "a"),
            E(EventTypes.WorkerFinished, new WorkerFinished(0, Tok(1000, 200), 4000, false, false, "done", 0.10m), 7, "ta", "a"),
            E(EventTypes.ChangesCommitted, new ChangesCommitted("c1", ["a.txt"]), 8, "ta", "a"),
            E(EventTypes.VerifyStarted, new VerifyStarted("build", "c1"), 9, "ta", "a"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true), 10, "ta", "a"),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("b", "tb", "codex", "capataz/job-job1/b", ["capataz/job-job1/a"]), 11),
            E(EventTypes.WorkerStarted, new WorkerStarted("codex"), 12, "tb", "b"),
            E(EventTypes.WorkerFinished, new WorkerFinished(0, Tok(500, 100), 3000, false, false, "done", 0.05m), 15, "tb", "b"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, Verified: false), 16, "tb", "b"),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["a", "b"], ["capataz/job-job1/a", "capataz/job-job1/b"]), 17),
        ], T0.AddHours(1));

        Assert.Equal(JobStatus.Completed, s.Status);
        Assert.True(s.IsTerminal);
        var a = s.Subtasks[0];
        Assert.Equal(SubtaskStatus.Succeeded, a.Status);
        Assert.Equal("ta", a.TaskId);
        Assert.Equal("capataz/job-job1/a", a.Branch);
        Assert.Equal("c1", a.Commit);
        Assert.Equal(4000, a.DurationMs);
        Assert.Equal(0.10m, a.CostUsd);
        Assert.Equal(SubtaskStatus.Succeeded, s.Subtasks[1].Status);
        Assert.Equal(["a", "b"], s.CompletedSubtasks);

        // lead 100/50 + workers 1000/200 + 500/100
        Assert.Equal(1600, s.Tokens.InputTokens);
        Assert.Equal(350, s.Tokens.OutputTokens);
        Assert.Equal(0.25m, s.LeadCostUsd);
        Assert.Equal(0.15m, s.WorkerCostUsd);
        Assert.Equal(0.40m, s.EstimatedCostUsd);
        Assert.Equal(17_000, s.DurationMs);
        Assert.Equal(T0, s.CreatedAt);
        Assert.Equal(T0.AddSeconds(17), s.UpdatedAt);
        Assert.Equal(_id, s.LastEventId);
    }

    [Fact]
    public void Running_status_statuses_follow_task_events()
    {
        var events = new List<TaskEvent>
        {
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "br", []), 2),
        };
        Assert.Equal(SubtaskStatus.Queued, JobProjection.Fold(events, T0).Subtasks[0].Status);
        Assert.Equal(JobStatus.Running, JobProjection.Fold(events, T0).Status);

        events.Add(E(EventTypes.WorkerStarted, new WorkerStarted("dsh"), 3, "ta", "a"));
        Assert.Equal(SubtaskStatus.Running, JobProjection.Fold(events, T0).Subtasks[0].Status);

        events.Add(E(EventTypes.VerifyStarted, new VerifyStarted("b", "c"), 4, "ta", "a"));
        Assert.Equal(SubtaskStatus.Verifying, JobProjection.Fold(events, T0).Subtasks[0].Status);
    }

    [Fact]
    public void Failure_marks_dependent_skipped()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(10, 5, 0.1m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "br", []), 2),
            E(EventTypes.WorkerStarted, new WorkerStarted("dsh"), 3, "ta", "a"),
            E(EventTypes.TaskFailed, new TaskFailed("worker crashed"), 4, "ta", "a"),
            E(JobEventTypes.SubtaskSkipped, new SubtaskSkipped("b", "dependency a failed"), 5),
            E(JobEventTypes.JobFailed, new JobFailed("subtask a failed: worker crashed; completed: []", []), 6),
        ], T0);

        Assert.Equal(JobStatus.Failed, s.Status);
        Assert.Equal(SubtaskStatus.Failed, s.Subtasks[0].Status);
        Assert.Equal("worker crashed", s.Subtasks[0].Reason);
        Assert.Equal(SubtaskStatus.Skipped, s.Subtasks[1].Status);
        Assert.Equal("dependency a failed", s.Subtasks[1].Reason);
        Assert.Contains("subtask a failed", s.Reason);
        Assert.Empty(s.CompletedSubtasks);
    }

    [Fact]
    public void Rejected_verification_fails_subtask()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "br", []), 2),
            E(EventTypes.TaskCompleted, new TaskCompleted(false), 3, "ta", "a"),
        ], T0);
        Assert.Equal(SubtaskStatus.Failed, s.Subtasks[0].Status);
    }

    [Fact]
    public void Rejected_plan_counts_all_lead_attempts()
    {
        var s = JobProjection.Fold([
            Created(),
            E(JobEventTypes.PlanRequested, new PlanRequested(1, "claude", false, null), 1),
            E(JobEventTypes.PlanRequested, new PlanRequested(2, "claude", false, "bad"), 5),
            E(JobEventTypes.PlanRejected, new PlanRejected("plan has a cycle", [Lead(100, 10, 0.2m), Lead(120, 12, 0.3m)]), 9),
            E(JobEventTypes.JobFailed, new JobFailed("plan rejected: plan has a cycle", []), 9),
        ], T0);

        Assert.Equal(JobStatus.Failed, s.Status);
        Assert.Null(s.Plan);
        Assert.Empty(s.Subtasks);
        Assert.Equal(2, s.PlanAttempts.Count);
        Assert.Equal(0.5m, s.LeadCostUsd);
        Assert.Equal(220, s.Tokens.InputTokens);
        Assert.Equal(22, s.Tokens.OutputTokens);
        Assert.Equal("plan rejected: plan has a cycle", s.Reason);
    }

    [Fact]
    public void Cancelled_job()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "br", []), 2),
            E(EventTypes.WorkerStarted, new WorkerStarted("dsh"), 3, "ta", "a"),
            E(EventTypes.TaskCancelled, new TaskCancelled("by user"), 4, "ta", "a"),
            E(JobEventTypes.SubtaskSkipped, new SubtaskSkipped("b", "job cancelled"), 4),
            E(JobEventTypes.JobCancelled, new JobCancelled("by user", []), 5),
        ], T0);

        Assert.Equal(JobStatus.Cancelled, s.Status);
        Assert.True(s.IsTerminal);
        Assert.Equal(SubtaskStatus.Cancelled, s.Subtasks[0].Status);
        Assert.Equal(SubtaskStatus.Skipped, s.Subtasks[1].Status);
        Assert.Equal("by user", s.Reason);
    }

    [Fact]
    public void A_subtask_completed_by_a_repair_has_the_commit_of_the_repair()
    {
        // Otherwise a resume, which compares it with the tip of the branch, does the subtask again.
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(100, 50, 0.25m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "br", []), 2),
            E(EventTypes.ChangesCommitted, new ChangesCommitted("c1", ["a.ts"]), 3, "ta", "a"),
            E(JobEventTypes.RepairFinished, new RepairFinished("subtask:a", 1, 1, true, "dsh", Tok(10, 5), 0.02m, 100, null), 4),
            E(JobEventTypes.SubtaskCompleted, new SubtaskCompleted("a", "ta", "c2", null, null), 5),
        ], T0);

        Assert.Equal((SubtaskStatus.Succeeded, "c2"), (s.Subtasks[0].Status, s.Subtasks[0].Commit));
    }

    [Fact]
    public void Integration_repair_and_cost_by_role()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(100, 50, 0.25m)),
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("a", "ta", "dsh", "br", []), 2),
            E(EventTypes.WorkerFinished, new WorkerFinished(0, Tok(1000, 200), 4000, false, false, "done", 0.10m), 3, "ta", "a"),
            E(JobEventTypes.RepairFinished, new RepairFinished("subtask:a", 1, 1, true, "dsh", Tok(10, 5), 0.02m, 100, null), 4, "ta", "a"),
            E(JobEventTypes.IntegrationMerged, new IntegrationMerged("capataz/job-job1/integration", "m1"), 5),
            E(JobEventTypes.JobVerifyFinished, new JobVerifyFinished(false, 1, false, ["fail1"]), 6),
            E(JobEventTypes.RepairFinished, new RepairFinished("integration", 1, 1, false, "dsh", Tok(20, 5), 0.03m, 100, "x"), 7),
            E(JobEventTypes.RepairFinished, new RepairFinished("integration", 2, 1, true, "claude", Tok(30, 5), 0.50m, 100, null), 8),
            E(JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, ["ok"]), 9),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["a"], [], "capataz/job-job1/integration", "m2"), 10),
        ], T0);

        Assert.Equal("capataz/job-job1/integration", s.IntegrationBranch);
        Assert.Equal("m2", s.IntegrationCommit);
        Assert.Equal("git merge capataz/job-job1/integration", s.SuggestedMergeCommand);
        Assert.Equal(["ok"], s.LastTestOutput);
        Assert.Null(s.FailureKind);
        Assert.Equal(new CostByRole(0.25m, 0.10m, 0.50m, 0.05m), s.CostByRole);
        Assert.Equal(0.90m, s.EstimatedCostUsd);
        Assert.Equal(100 + 1000 + 10 + 20 + 30, s.Tokens.InputTokens);
    }

    [Fact]
    public void Needs_human_failure_keeps_test_output()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0m)),
            E(JobEventTypes.JobFailed, new JobFailed("needs_human", [], "needs_human", ["boom"]), 5),
        ], T0);
        Assert.Equal("needs_human", s.FailureKind);
        Assert.Equal(["boom"], s.LastTestOutput);
        Assert.Null(s.SuggestedMergeCommand);
    }

    [Fact]
    public void Old_stream_has_safe_defaults()
    {
        var s = JobProjection.Fold([
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0.1m)),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, [], []), 5),
        ], T0);
        Assert.Null(s.IntegrationBranch);
        Assert.Null(s.SuggestedMergeCommand);
        Assert.Empty(s.LastTestOutput);
        Assert.Equal(new CostByRole(0.1m, 0m, 0m, 0m), s.CostByRole);
    }

    [Fact]
    public void Completed_job_gathers_what_its_subtasks_left()
    {
        var events = new List<TaskEvent>
        {
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0m)),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, Partial: "item 64"), 3, "ta", "a"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, Partial: "item 65"), 4, "tb", "b"),
        };
        Assert.Null(JobProjection.Fold(events, T0).Partial);

        events.Add(E(JobEventTypes.JobCompleted, new JobCompleted(false, ["a", "b"], []), 5));
        var s = JobProjection.Fold(events, T0);

        Assert.Equal(["item 64", "item 65"], s.Subtasks.Select(x => x.Partial!));
        Assert.Equal("a: item 64; b: item 65", s.Partial);
    }

    [Theory]
    [InlineData(false, "commit not made", "commit not made")]
    [InlineData(true, null, null)]
    [InlineData(false, null, null)]
    public void Completed_job_distinguishes_partial_from_unverified(bool verified, string? partial, string? expected)
    {
        var events = new List<TaskEvent> {
            Created(),
            PlanCreated(new Plan(new List<Subtask> { new Subtask("main", "Commit", "desc", new List<string> { "a.txt" }, new List<string>(), "ok", "dsh") }), Lead(1, 1, 0m)),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, verified, Partial: partial), 3, "ta", "main"),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, new List<string> { "main" }, []), 5)
        };
        var s = JobProjection.Fold(events, T0);
        Assert.Equal(partial, s.Subtasks[0].Partial);
        Assert.Equal(expected, s.Partial);
        Assert.Empty(s.Missing);
    }

    [Theory]
    [InlineData(null, false, "a: item 64")]
    [InlineData("", false, null)]
    [InlineData("o prazo", false, "o prazo")]
    [InlineData("", true, "a: item 64")]
    public void A_repair_says_again_what_is_left_until_it_is_undone(string? said, bool undone, string? partial)
    {
        var events = new List<TaskEvent>
        {
            Created(),
            PlanCreated(TwoSubtasks(), Lead(1, 1, 0m)),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, Partial: "item 64"), 3, "ta", "a"),
            E(JobEventTypes.RepairFinished, new RepairFinished("integration", 1, 1, true, "dsh", null, null, 1, null, Partial: said), 4),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["a", "b"], []), 6),
        };
        if (undone)
            events.Insert(4, E(JobEventTypes.RepairUndone, new RepairUndone("c1", 1), 5));

        Assert.Equal(partial, JobProjection.Fold(events, T0).Partial);
    }

    [Fact]
    public void A_single_subtask_gives_its_reason_as_it_is_and_the_answer_loses_the_status_line()
    {
        var plan = new Plan([new Subtask("a", "A", "desc", ["a.txt"], [], "ok", "dsh")]);
        var s = JobProjection.Fold([
            E(JobEventTypes.JobCreated,
                new JobCreated("C:/repo", "why?", null, null, ["dsh"], "HEAD", "abc", false, Question: true,
                    ContextCut: true, Behind: new RemoteBehind("origin/main", "def")), 0),
            PlanCreated(plan),
            E(EventTypes.WorkerFinished,
                new WorkerFinished(0, null, 1, false, false, "Half of it.\n\nSTATUS: partial - the other half"), 2, "ta", "a"),
            E(EventTypes.TaskCompleted, new TaskCompleted(true, false, Partial: "the other half"), 3, "ta", "a"),
            E(JobEventTypes.JobCompleted, new JobCompleted(false, ["a"], []), 4),
        ], T0);

        Assert.Equal("Half of it.", s.Answer);
        Assert.Equal("the other half", s.Partial);
        Assert.True(s.ContextCut);
        Assert.Equal(new RemoteBehind("origin/main", "def"), s.Behind);
    }

    [Fact]
    public void A_message_that_is_only_the_status_line_is_not_an_answer()
    {
        var s = JobProjection.Fold([
            E(JobEventTypes.JobCreated,
                new JobCreated("C:/repo", "why?", null, null, ["dsh"], "HEAD", "abc", false, Question: true), 0),
            PlanCreated(TwoSubtasks()),
            E(EventTypes.WorkerFinished, new WorkerFinished(0, null, 1, false, false, "STATUS: complete"), 2, "ta", "a"),
        ], T0);

        Assert.Null(s.Answer);
        Assert.Null(s.Partial);
        Assert.False(s.ContextCut);
        Assert.Null(s.Behind);
    }

    [Fact]
    public void Unfinished_job_duration_runs_until_now()
    {
        var s = JobProjection.Fold([Created()], T0.AddSeconds(42));
        Assert.Equal(JobStatus.Planning, s.Status);
        Assert.Equal(42_000, s.DurationMs);
        Assert.False(s.IsTerminal);
    }
}
