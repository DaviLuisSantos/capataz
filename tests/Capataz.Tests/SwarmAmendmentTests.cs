using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class SwarmAmendmentTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static Subtask S(string id, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", "fake");

    private static Plan P(params Subtask[] subtasks) => new(subtasks);

    private static WorkerHandoff Needs(params string[] files) => new([.. files.Select(f => new HandoffNote(f, "why"))], [], [], []);

    private static SubtaskOutcome Done(string id, WorkerHandoff? handoff = null, string? partial = null) =>
        new(id, "task-" + id, true, null, null, Handoff: handoff, Partial: partial);

    private static SubtaskOutcome Failed(string id, string reason = "it broke", WorkerHandoff? handoff = null) =>
        new(id, "task-" + id, false, reason, null, Handoff: handoff);

    /// <summary>A, with B waiting for it and C on its own; A runs.</summary>
    private static (Plan Plan, SwarmBoard Board) Running()
    {
        var plan = P(S("A"), S("B", "A"), S("C"));
        var board = new SwarmBoard(plan, ["A", "B", "C"]);
        board.Start("A");
        return (plan, board);
    }

    [Theory]
    [InlineData("new.txt", ReplanAction.Amend, AmendmentTriggers.FreeFile, null)]
    [InlineData("C.txt", ReplanAction.Amend, AmendmentTriggers.OwnedFile, null)]
    [InlineData("B.txt", ReplanAction.Amend, AmendmentTriggers.JoinedFile, null)]
    [InlineData("locked.txt", ReplanAction.Block, AmendmentTriggers.FreeFile, BlockReasons.Protected)]
    [InlineData("A.txt", ReplanAction.None, null, null)]
    [InlineData("../out.txt", ReplanAction.None, null, null)]
    public void A_file_asked_for_is_solved_by_rule(string file, ReplanAction action, string? trigger, string? block)
    {
        var (plan, board) = Running();

        var decision = new Replanner(3, 8, f => f == "locked.txt").Decide(plan, board, "A", Done("A", Needs(file)));

        Assert.Equal((action, trigger, block), (decision.Action, decision.Trigger, decision.BlockReason));
        if (decision.Amendment is not { } amendment)
            return;
        var next = PlanAmender.Apply(plan, amendment);
        var owner = trigger == AmendmentTriggers.JoinedFile ? Assert.Single(amendment.Added) : next.Subtasks.Single(s => s.Id == "A");
        Assert.Contains(file, owner.Files);
        Assert.Equal(trigger switch
        {
            AmendmentTriggers.OwnedFile => ["C"],
            AmendmentTriggers.JoinedFile => ["A", "B"],
            _ => [],
        }, owner.DependsOn.Order());
    }

    [Fact]
    public void The_same_file_asked_twice_is_refused_and_so_is_one_past_the_limit()
    {
        var (plan, board) = Running();
        var replanner = new Replanner(1, 8);
        var first = replanner.Decide(plan, board, "A", Done("A", Needs("new.txt")));
        replanner.Record(first.Amendment!);
        plan = PlanAmender.Apply(plan, first.Amendment!);

        Assert.Equal(BlockReasons.Repeated, replanner.Decide(plan, board, "A", Failed("A", handoff: Needs("new.txt"))).BlockReason);
        Assert.Equal(BlockReasons.Limit, replanner.Decide(plan, board, "A", Done("A", Needs("other.txt"))).BlockReason);
        Assert.False(replanner.HasRoom);
    }

    [Theory]
    [InlineData("A", "it broke", ReplanAction.Ask)]
    // Nobody waits for C, and no other subtask brings a quota back.
    [InlineData("C", "it broke", ReplanAction.None)]
    [InlineData("A", JobScheduler.NoWorkerWithQuota, ReplanAction.None)]
    public void A_failure_asks_a_lead_only_when_others_wait_for_it(string id, string reason, ReplanAction expected)
    {
        var (plan, board) = Running();

        Assert.Equal(expected, new Replanner(3, 8).Decide(plan, board, id, Failed(id, reason)).Action);
    }

    /// <summary>A changed a file of C and a migration, which D also writes; B already waits for A.</summary>
    [Fact]
    public void A_change_outside_the_scope_makes_who_did_not_start_wait_for_it()
    {
        var plan = P(S("A"), S("B", "A"), S("C"), S("D") with { Files = ["db/migrations/2.sql"] }, S("E"));
        var board = new SwarmBoard(plan, ["A", "B", "C", "D", "E"]);
        board.Start("A");
        string[] outside = ["C.txt", "db/migrations/1.sql", "B.txt"];

        var amendment = new Replanner(3, 8, reorders: true).Reorder(plan, board, "A", outside)!;

        Assert.Equal((AmendmentTriggers.OutsideScope, "A"), (amendment.Trigger, amendment.Subtask));
        Assert.Equal(["C", "D"], amendment.Replaced.Select(s => s.Id));
        Assert.All(amendment.Replaced, s => Assert.Equal(["A"], s.DependsOn));
        Assert.Null(new Replanner(3, 8).Reorder(plan, board, "A", outside));
        board.Start("C");
        Assert.Null(new Replanner(3, 8, reorders: true).Reorder(plan, board, "A", ["C.txt"]));
    }

    [Fact]
    public void What_a_lead_wrote_takes_the_place_of_the_failed_subtask_and_never_asks_a_lead_again()
    {
        var (plan, board) = Running();
        var replanner = new Replanner(3, 8);
        var decision = replanner.Decide(plan, board, "A", Failed("A"));
        replanner.AskBegins();

        // "B" waits for the failed one: depending on it would be a cycle.
        var (amendment, error) = replanner.Finish(
            plan, board, decision, "A", [S("one"), S("two", "one", "B") with { Files = ["two.txt"] }], null, ["fake"]);

        Assert.Null(error);
        replanner.Record(amendment!);
        var next = PlanAmender.Apply(plan, amendment!);
        board.Amend(next, [.. next.Subtasks.Select(s => s.Id)]);
        Assert.Equal(["B", "C", "a1-one", "a1-two"], next.Subtasks.Select(s => s.Id));
        Assert.Equal(["a1-one", "a1-two"], next.Subtasks[0].DependsOn.Order());
        Assert.Equal(["a1-one"], next.Subtasks[3].DependsOn);
        board.Start("a1-one");
        Assert.Equal(ReplanAction.None, replanner.Decide(next, board, "a1-one", Failed("a1-one")).Action);
    }

    [Theory]
    [InlineData("max_steps: worker timed out after 900s", 1, AmendmentTriggers.Shrink)]
    [InlineData("Worker timed out after 900s; process tree killed.", 1, AmendmentTriggers.Shrink)]
    [InlineData("build failed: error CS0103", 3, AmendmentTriggers.Shrink)]
    [InlineData("build failed: error CS0103", 2, null)]
    [InlineData(JobScheduler.NoWorkerWithQuota, 3, null)]
    public void A_large_subtask_that_failed_is_split_also_when_nobody_waits_for_it(string reason, int files, string? trigger)
    {
        var plan = P(S("A") with { Files = [.. Enumerable.Range(1, files).Select(i => $"{i}.txt")] });
        var board = new SwarmBoard(plan, ["A"]);
        board.Start("A");
        var replanner = new Replanner(3, 8, shrinkOnly: true);

        Assert.Equal(trigger, replanner.Decide(plan, board, "A", Failed("A", reason)).Trigger);
        Assert.Null(replanner.Decide(plan, board, "A", Failed("A", reason) with { NeedsUser = true }).Trigger);
        Assert.Null(replanner.Decide(plan, board, "A", Done("A", Needs("new.txt"), partial: "the rest")).Trigger);
    }

    [Fact]
    public async Task The_only_subtask_of_a_job_is_split_when_it_fails_and_its_parts_run_in_sequence()
    {
        SubtaskOutcome Run(SubtaskRunRequest r) =>
            r.Subtask.Id == "main" ? Failed("main", "max_steps: worker timed out after 900s") : Done(r.Subtask.Id);

        var (result, runner, state) = await RunAsync(new Replanner(3, 8, shrinkOnly: true), P(S("main")), Run, S("one"), S("two"));

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["main", "a1-one", "a1-two"], runner.Requests.Select(r => r.Subtask.Id));
        Assert.Equal(["a1-one"], runner.Requests[2].Subtask.DependsOn);
        Assert.All(runner.Requests, r => Assert.False(r.Swarm));
        Assert.All(state.Subtasks, s => Assert.Equal(AmendmentTriggers.Shrink, s.AddedBy));

        var (same, _, _) = await RunAsync(new Replanner(3, 8, shrinkOnly: true), P(S("main")), Run, S("again"));
        Assert.Contains("subtask main failed", same.FailureReason);
    }

    [Fact]
    public async Task Facts_are_kept_only_when_the_commit_confirms_them()
    {
        var facts = new SwarmFacts();
        await facts.AddAsync("A",
            new WorkerHandoff([], [], [new("Api.Save(int id)", "takes an id"), new("Api.Gone", "invented")],
                [new("other.txt:3", "is generated"), new("B.txt:7", "has a lock"), new("missing.txt", "invented")]),
            path => Task.FromResult(path != "missing.txt"),
            () => Task.FromResult("+++ b/Api.cs\n-void Save()\n+void Save(int id)\n unchanged Gone"));

        Assert.Equal("- B.txt:7: has a lock (A)\n- changed Api.Save(int id): takes an id (A)\n- other.txt:3: is generated (A)\n", facts.For(S("B")));
        Assert.Null(facts.For(S("A")));
    }

    private sealed class ScriptedRunner(Func<SubtaskRunRequest, SubtaskOutcome> run) : ISubtaskRunner
    {
        public List<SubtaskRunRequest> Requests { get; } = [];

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request);
            return Task.FromResult(run(request));
        }
    }

    private static async Task<(ScheduleResult Result, ScriptedRunner Runner, JobState State)> RunAsync(
        Plan plan, Func<SubtaskRunRequest, SubtaskOutcome> run, params Subtask[] written) => await RunAsync(new Replanner(3, 8), plan, run, written);

    private static async Task<(ScheduleResult Result, ScriptedRunner Runner, JobState State)> RunAsync(
        Replanner replanner, Plan plan, Func<SubtaskRunRequest, SubtaskOutcome> run, params Subtask[] written)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);
        await h.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), new EventScope(jobId, null), default);
        var runner = new ScriptedRunner(run);
        var usage = new LeadUsage(null, 0.5m, 10, null, false);
        var swarm = new SwarmRun(plan, replanner, (_, _) => Task.FromResult(new AmendmentDraft(written, null, usage)), ["fake"]);

        var result = await Build.JobScheduler(runner, h.Store, h.Repair, paths: h.Paths)
            .RunAsync(jobId, plan, job, 60, CancellationToken.None, swarm: swarm).WaitAsync(TestTimeout);

        var events = await h.Store.ReadJobAsync(jobId, 0, default);
        Assert.Equal((result.Plan ?? plan).Subtasks.Select(s => s.Id), EffectivePlan.From(events)!.Subtasks.Select(s => s.Id));
        return (result, runner, JobProjection.Fold(events, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_subtask_that_needs_a_free_file_runs_again_with_it()
    {
        var (result, runner, state) = await RunAsync(P(S("A"), S("B", "A")), r =>
            r.Subtask.Id == "A" && r.Subtask.Files.Count == 1 ? Failed("A", handoff: Needs("new.txt")) : Done(r.Subtask.Id));

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["A", "A", "B"], runner.Requests.Select(r => r.Subtask.Id));
        Assert.Equal(["A.txt", "new.txt"], runner.Requests[1].Subtask.Files);
        Assert.Equal(["A.txt", "new.txt"], state.Plan!.Subtasks[0].Files);
    }

    [Fact]
    public async Task What_was_left_undone_is_finished_before_the_dependents_start()
    {
        var (result, runner, state) = await RunAsync(P(S("A"), S("B", "A")),
            r => Done(r.Subtask.Id, partial: r.Subtask.Id == "A" ? "the second half" : null), S("rest"));

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["A", "a1-rest", "B"], runner.Requests.Select(r => r.Subtask.Id));
        Assert.Equal(["A", "B", "a1-rest"], state.Subtasks.Select(s => s.Id));
        Assert.Equal(0.5m, state.CostByRole.Lead);
    }

    [Fact]
    public async Task A_failed_subtask_is_replaced_and_an_unusable_answer_leaves_it_failed()
    {
        SubtaskOutcome Run(SubtaskRunRequest r) => r.Subtask.Id == "A" ? Failed("A") : Done(r.Subtask.Id);

        var (replaced, _, state) = await RunAsync(P(S("A"), S("B", "A")), Run, S("again"));
        Assert.True(replaced.Succeeded, replaced.FailureReason);
        Assert.Equal(["B", "a1-again"], state.Subtasks.Select(s => s.Id));

        var (refused, runner, _) = await RunAsync(P(S("A"), S("B", "A")), Run, S("1"), S("2"), S("3"), S("4"));
        Assert.False(refused.Succeeded);
        Assert.Contains("subtask A failed", refused.FailureReason);
        Assert.DoesNotContain(runner.Requests, r => r.Subtask.Id == "B");
    }

    [Fact]
    public void The_job_shows_how_its_plan_changed_and_what_that_gave()
    {
        var at = UsageEnv.Utc(2026, 3, 9);
        var id = 0;
        TaskEvent E<T>(string type, T payload, string task = "job", string? subtask = null) => new(
            ++id, task, id, type, at.AddSeconds(id), JsonSerializer.SerializeToElement(payload, CapatazJson.Options), "job", subtask);
        IEnumerable<TaskEvent> Ran(string subtask) =>
        [
            E(JobEventTypes.SubtaskScheduled, new SubtaskScheduled(subtask, "task-" + subtask, "fake", "b", [])),
            E(EventTypes.TaskCompleted, new TaskCompleted(true), "task-" + subtask, subtask),
        ];

        List<TaskEvent> events =
        [
            E(JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "main", "abc", false)),
            E(JobEventTypes.PlanCreated, new PlanCreated(1, P(S("A"), S("B")), [], [])),
            E(JobEventTypes.SwarmDecided, new SwarmDecided("auto", true, "split", 2, 2, 2)),
            .. Ran("A"),
            E(JobEventTypes.SubtaskIntegrated, new SubtaskIntegrated("A", "c1")),
            E(JobEventTypes.PlanAmended, new PlanAmendment(1, AmendmentTriggers.Partial, [S("a1-rest", "A")], [], [], "left", null, "A")),
            .. Ran("a1-rest"),
            .. Ran("B"),
            E(JobEventTypes.SubtaskBlocked, new SubtaskBlocked("B", BlockReasons.Conflict, "A.txt", false)),
        ];
        var running = JobProjection.Fold(events, at.AddMinutes(5));

        Assert.True(running.Subtasks.Single(s => s.Id == "A").Integrated);
        var added = running.Subtasks.Single(s => s.Id == "a1-rest");
        Assert.Equal((AmendmentTriggers.Partial, "A"), (added.AddedBy, added.AddedFor));
        var blocked = running.Subtasks.Single(s => s.Id == "B");
        Assert.Equal((BlockReasons.Conflict, SubtaskStatus.Failed), (blocked.Blocked, blocked.Status));

        var swarm = JsonSerializer.SerializeToElement(McpJobView.Job(running), CapatazJson.Options).GetProperty("swarm");
        Assert.True(swarm.GetProperty("split").GetBoolean());
        Assert.Equal("a1-rest", swarm.GetProperty("amendments")[0].GetProperty("added")[0].GetString());
        Assert.Equal("A", swarm.GetProperty("integrated")[0].GetString());

        // Tried again, it has nothing refused any more.
        Assert.Null(JobProjection.Fold([.. events, .. Ran("B")], at.AddMinutes(5)).Subtasks.Single(s => s.Id == "B").Blocked);

        events.Add(E(JobEventTypes.JobCompleted, new JobCompleted(false, ["A", "a1-rest"], [], "b", "c")));
        var stats = SwarmStats.Compute([events], at.AddMinutes(5))!;
        Assert.Equal((1, 1), (stats.Amended, stats.AmendedDelivered));
    }
}
