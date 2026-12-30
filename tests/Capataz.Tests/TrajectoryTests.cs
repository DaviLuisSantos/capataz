using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Stats;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Trajectory signals of a worker run, the early-escalation rule and its shadow report (issue #38).</summary>
public class TrajectoryTests
{
    private static string Read(string file) => $$$"""{"type":"tool_call","tool":"read","input":{"file_path":"{{{file}}}"}}""";
    private static string Edit(string file) => $$$"""{"type":"tool_call","tool":"edit","input":{"file_path":"{{{file}}}"}}""";
    private static string Pwsh(string command) => $$$"""{"type":"tool_call","tool":"pwsh","input":{"command":"{{{command}}}"}}""";
    private const string Ok = """{"type":"tool_result","status":"completed","result":"fine"}""";
    private const string Error = """{"type":"tool_result","status":"error","result":"file not found\nmore"}""";

    private static TrajectoryOptions Rule(int noChange = 0, int repeatedCall = 0, int repeatedError = 0, bool escalate = true) => new()
    {
        EarlyEscalate = escalate,
        MaxCallsWithoutFileChange = noChange,
        MaxRepeatedCall = repeatedCall,
        MaxRepeatedError = repeatedError,
    };

    [Fact]
    public void Signals_are_extracted_from_a_synthetic_activity_sequence()
    {
        string[] lines =
        [
            Read("a.cs"), Ok, Read("b.cs"), Ok, Read("a.cs"), Ok,
            Edit("a.cs"), Ok,
            Pwsh("dotnet build"), Error, Pwsh("dotnet build"), Error, Read("c.cs"), Ok,
            Pwsh("git checkout -- a.cs"), Ok,
            Edit("b.cs"), Ok, Read("a.cs"), Ok,
        ];

        var summary = TrajectoryShadow.Replay(lines, Rule(), readOnly: false);

        Assert.Equal(10, summary.ToolCalls);
        Assert.Equal(2, summary.FileChanges);
        Assert.Equal(4, summary.FirstFileChangeAt);
        Assert.Equal(4, summary.MaxCallsWithoutFileChange); // calls 5..8 after the first edit, before the second
        Assert.Equal(1, summary.CallsSinceFileChange);
        Assert.Equal(3, summary.MaxRepeatedCall); // read a.cs
        Assert.Equal(2, summary.ToolErrors);
        Assert.Equal(2, summary.MaxConsecutiveErrors);
        Assert.Equal(2, summary.MaxRepeatedError);
        Assert.Equal(1, summary.RevertCommands);
        Assert.Null(summary.Rule);
        Assert.Null(summary.MaxSecondsWithoutFileChange); // a replay has no clock
    }

    [Fact]
    public void A_successful_call_ends_a_run_of_consecutive_errors()
    {
        var summary = TrajectoryShadow.Replay(
            [Pwsh("x"), Error, Pwsh("y"), Ok, Pwsh("z"), Error, Pwsh("w"), Error, Pwsh("v"), Error], Rule(), readOnly: false);

        Assert.Equal(4, summary.ToolErrors);
        Assert.Equal(3, summary.MaxConsecutiveErrors);
    }

    [Fact]
    public void The_rule_fires_after_n_calls_without_a_file_change_and_asks_for_a_cancel()
    {
        var tracker = new TrajectoryTracker(Rule(noChange: 3), readOnly: false);

        Assert.Null(tracker.FeedActivity(new WorkerActivity(1, "read", "a", null, null)));
        Assert.Null(tracker.FeedActivity(new WorkerActivity(2, "edit", "a", null, null)));
        Assert.Null(tracker.FeedActivity(new WorkerActivity(3, "read", "b", null, null)));
        Assert.Null(tracker.FeedActivity(new WorkerActivity(4, "grep", "x", null, null)));
        var reason = tracker.FeedActivity(new WorkerActivity(5, "read", "c", null, null));

        Assert.Equal("no progress: 3 tool calls since the last file change", reason);
        var summary = tracker.Summary();
        Assert.True(summary.Escalated);
        Assert.Equal(5, summary.RuleAt);
        Assert.Equal(reason, summary.Rule);
    }

    [Fact]
    public void Before_any_change_the_reason_says_nothing_was_changed()
    {
        var summary = TrajectoryShadow.Replay([Read("a"), Read("b"), Read("c")], Rule(noChange: 3), readOnly: false);

        Assert.Equal("no progress: 3 tool calls without changing any file", summary.Rule);
    }

    [Fact]
    public void TrajectoryTracker_nudges_at_20_and_45_calls_and_escalates_at_60_without_file_change()
    {
        var at = new List<(int Call, string Rule)>();
        var call = 0;
        var tracker = new TrajectoryTracker(onNudge: n => at.Add((call, n.Rule)));

        string? reason = null;
        while (reason is null && call < 100)
            reason = tracker.FeedActivity(new WorkerActivity(++call, "read", $"file{call}", null, null));

        Assert.Equal([(20, NudgeRules.NoFileChange), (45, NudgeRules.NoFileChange)], at);
        Assert.Equal(60, call);
    }

    [Fact]
    public void Tracker_detects_agent_monologue_and_edit_thrash()
    {
        const string say = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"I will edit it.\"}]}}";
        var rules = new List<string>();
        var tracker = new TrajectoryTracker(onNudge: n => rules.Add(n.Rule));

        tracker.FeedLine(say);
        tracker.FeedLine(say);
        tracker.FeedActivity(new WorkerActivity(1, "read", "a", null, null));
        tracker.FeedLine(say);
        tracker.FeedLine(say);
        Assert.Empty(rules);
        tracker.FeedLine(say);
        Assert.Equal([NudgeRules.Monologue], rules);

        // Edits that build a file up are progress; the same error after each of them is not.
        for (var i = 0; i < 5; i++)
            tracker.FeedActivity(new WorkerActivity(null, "edit", "built.cs", null, null));
        Assert.Single(rules);
        for (var i = 0; i < 3; i++)
        {
            tracker.FeedActivity(new WorkerActivity(null, "edit", "stuck.cs", null, null));
            tracker.FeedLine(Error);
        }
        Assert.Equal([NudgeRules.Monologue, NudgeRules.EditThrash], rules);
    }

    [Fact]
    public void In_shadow_mode_the_rule_is_recorded_but_never_cancels()
    {
        var tracker = new TrajectoryTracker(Rule(noChange: 2, escalate: false), readOnly: false);

        Assert.Null(tracker.FeedActivity(new WorkerActivity(null, "read", "a", null, null)));
        Assert.Null(tracker.FeedActivity(new WorkerActivity(null, "read", "b", null, null)));
        Assert.Null(tracker.FeedActivity(new WorkerActivity(null, "read", "c", null, null)));

        Assert.Null(tracker.TriggeredReason);
        var summary = tracker.Summary();
        Assert.False(summary.Escalated);
        Assert.Equal(2, summary.RuleAt); // the first time it would have fired
        Assert.NotNull(summary.Rule);
    }

    [Fact]
    public void A_read_only_run_is_never_cut_for_not_changing_files()
    {
        var summary = TrajectoryShadow.Replay([.. Enumerable.Range(0, 10).Select(i => Read($"f{i}"))], Rule(noChange: 3), readOnly: true);

        Assert.Null(summary.Rule);
        Assert.Equal(10, summary.MaxCallsWithoutFileChange);
    }

    [Fact]
    public void The_repeated_call_and_repeated_error_rules_fire_when_set()
    {
        var calls = TrajectoryShadow.Replay([Read("a"), Read("b"), Read("a"), Read("a")], Rule(repeatedCall: 3), readOnly: false);
        Assert.Equal("no progress: 'read' on 'a' called 3 times", calls.Rule);
        Assert.Equal(4, calls.RuleAt);

        // Edits of the same file are progress, not a loop.
        var edits = TrajectoryShadow.Replay([Edit("a"), Edit("a"), Edit("a"), Edit("a")], Rule(repeatedCall: 3), readOnly: false);
        Assert.Null(edits.Rule);

        var errors = TrajectoryShadow.Replay([Pwsh("a"), Error, Pwsh("b"), Error], Rule(repeatedError: 2), readOnly: false);
        Assert.Equal("no progress: the same error 2 times: file not found", errors.Rule);
    }

    [Theory]
    [InlineData("""{"type":"item.completed","item":{"type":"command_execution","command":"x","aggregated_output":"boom\nlast line","exit_code":1,"status":"failed"}}""", "last line")]
    [InlineData("""{"type":"item.completed","item":{"type":"command_execution","command":"x","aggregated_output":"ok","exit_code":0,"status":"completed"}}""", null)]
    [InlineData("""{"method":"item/completed","params":{"item":{"type":"commandExecution","exitCode":2,"aggregatedOutput":"bad"}}}""", "bad")]
    [InlineData("""{"event":"step_update","step_update":{"state":"ERROR","step_type":"tool","tool_info":{"error":{"message":"denied"}}}}""", "denied")]
    [InlineData("""{"event":"step_update","step_update":{"state":"DONE","step_type":"tool","tool_info":{"output":"Command exited with code 1.\nnope"}}}""", "nope")]
    [InlineData("""{"event":"step_update","step_update":{"state":"DONE","step_type":"tool","tool_info":{"output":"Command exited with code 0."}}}""", null)]
    [InlineData("""{"type":"user","message":{"content":[{"type":"tool_result","is_error":true,"content":"no such file"}]}}""", "no such file")]
    [InlineData("""{"type":"tool_result","status":"completed","result":"error in text is not an error"}""", null)]
    [InlineData("not json", null)]
    public void Tool_errors_are_read_from_every_worker_format(string line, string? expected) =>
        Assert.Equal(expected, TrajectoryTracker.ToolError(line));

    [Fact]
    public void The_shadow_report_counts_hits_on_failures_and_false_positives_on_successes()
    {
        var options = Rule(noChange: 3, escalate: false);
        TrajectorySummary Run(int reads, bool edit) => TrajectoryShadow.Replay(
            [.. (edit ? [Edit("x")] : Array.Empty<string>()), .. Enumerable.Range(0, reads).Select(i => Read($"f{i}"))], options, readOnly: false);
        ShadowRun[] runs =
        [
            new("t1", "j1", "dsh", Succeeded: false, Run(10, edit: false)), // fires at call 3 of 10: 7 calls saved
            new("t2", "j2", "dsh", Succeeded: true, Run(5, edit: false)),   // false positive
            new("t3", "j3", "codex", Succeeded: true, Run(1, edit: true)),  // quiet
            new("t4", "j4", "codex", Succeeded: false, Run(2, edit: true)), // missed
            new("t5", "j5", "dsh", Succeeded: false, Run(9, edit: false), Escalated: true), // cut by the rule: apart
        ];

        var report = TrajectoryShadow.Build(runs, options, withoutTrajectory: 2);

        Assert.Equal(4, report.Runs);
        Assert.Equal(2, report.Failed);
        Assert.Equal(2, report.Succeeded);
        Assert.Equal(1, report.FlaggedFailed);
        Assert.Equal(1, report.FlaggedSucceeded);
        Assert.Equal(7, report.CallsSaved);
        Assert.Equal(1, report.Escalated);
        Assert.Equal(2, report.WithoutTrajectory);
        Assert.Equal(["t1", "t2"], report.Flags.Select(f => f.TaskId));
        Assert.False(report.EarlyEscalate);
        Assert.Equal(3, report.MaxCallsWithoutFileChange);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_shadow_service_replays_worker_logs_of_finished_tasks()
    {
        await using var harness = await CoreHarness.CreateAsync();
        async Task Seed(string id, string prompt, string end, object payload, IEnumerable<string> log)
        {
            await harness.Store.AppendAsync(id, EventTypes.TaskCreated,
                new TaskCreated("repo", prompt, "dsh", null, 60, "main", "c0"), CancellationToken.None);
            await harness.Store.AppendAsync(id, EventTypes.WorkerStarted, new WorkerStarted("dsh"), CancellationToken.None);
            await harness.Store.AppendAsync(id, end, payload, CancellationToken.None);
            await File.WriteAllLinesAsync(harness.Paths.WorkerLog(id), log);
        }
        var reads = Enumerable.Range(0, 5).Select(i => Read($"f{i}")).ToList();
        await Seed("lost", "Change it", EventTypes.TaskFailed, new TaskFailed("max_steps: step limit reached"), reads);
        await Seed("asked", $"What is it?\n{WorkerPrompts.ReadOnly}", EventTypes.TaskCompleted, new TaskCompleted(true, false), reads);
        await Seed("fine", "Change it", EventTypes.TaskCompleted, new TaskCompleted(true), [Read("a"), Edit("a")]);
        await Seed("empty", "Change it", EventTypes.TaskFailed, new TaskFailed("quota"), ["plain text"]);
        var options = new CapatazOptions();
        options.Trajectory.MaxCallsWithoutFileChange = 3;
        var shadow = new TrajectoryShadow(harness.Store, harness.Paths, Options.Create(options));

        var report = await shadow.GetAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, CancellationToken.None);

        Assert.Equal(3, report.Runs);
        Assert.Equal(1, report.WithoutTrajectory);
        var flag = Assert.Single(report.Flags); // the read-only run is never flagged for not changing files
        Assert.Equal(("lost", false, 3, 5), (flag.TaskId, flag.Succeeded, flag.RuleAt, flag.ToolCalls));
        Assert.Equal(2, report.CallsSaved);
    }

    /// <summary>Reads a different file on every call and never changes one, until it is cancelled.</summary>
    private sealed class WanderingWorker(int calls, bool hang = true) : IWorker
    {
        public string Name => "wanderer";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            for (var i = 0; i < calls; i++)
            {
                await onProgress(new OutputLine(OutputStream.StdOut, Read($"f{i}.cs")));
                await onProgress(new OutputLine(OutputStream.StdOut, Ok));
            }
            if (hang)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return new WorkerResult(0, null, "done", false, false, TimeSpan.Zero);
        }
    }

    private static async Task<(TaskState State, IReadOnlyList<TaskEvent> Events)> RunTaskAsync(IWorker worker, TrajectoryOptions trajectory)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var registry = new WorkerRegistry([worker]);
        var tasks = Build.TaskService(harness.Store, new TaskQueue(), registry, harness.Worktrees, harness.Guard);
        var options = new CapatazOptions { Trajectory = trajectory };
        var orchestrator = Build.TaskOrchestrator(
            harness.Store, harness.Hub, registry, harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, options: Options.Create(options));

        var created = await tasks.CreateAsync(new CreateTaskRequest(repo.Path, "Change things", worker.Name, "git status", 60, null));
        await orchestrator.RunAsync(created.Id, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        return ((await tasks.GetAsync(created.Id))!, await harness.Store.ReadAsync(created.Id));
    }

    [Fact]
    public async Task With_early_escalation_on_a_run_without_progress_is_cancelled_as_stuck_and_recorded()
    {
        var (state, events) = await RunTaskAsync(new WanderingWorker(8), Rule(noChange: 5));

        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        // The stuck prefix sends it to the same repair and escalation ladder as a loop.
        Assert.StartsWith($"{WorkerFailures.Stuck}: no progress: 5 tool calls without changing any file", state.Reason);
        var escalated = Assert.Single(events, e => e.Type == EventTypes.TrajectoryEscalated).GetPayload<TrajectoryEscalated>();
        Assert.StartsWith("no progress", escalated.Reason);
        Assert.Equal(5, escalated.Trajectory.RuleAt);
        var finished = Assert.Single(events, e => e.Type == EventTypes.WorkerFinished).GetPayload<WorkerFinished>();
        Assert.NotNull(finished.Trajectory);
        Assert.True(finished.Trajectory!.Escalated);
        Assert.Equal(0, finished.Trajectory.FileChanges);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task In_shadow_mode_the_run_goes_on_and_the_verdict_is_stored_on_worker_finished()
    {
        var (state, events) = await RunTaskAsync(new WanderingWorker(8, hang: false), Rule(noChange: 5, escalate: false));

        Assert.DoesNotContain(events, e => e.Type == EventTypes.TrajectoryEscalated);
        Assert.DoesNotContain(WorkerFailures.Stuck, state.Reason ?? "");
        var finished = Assert.Single(events, e => e.Type == EventTypes.WorkerFinished).GetPayload<WorkerFinished>();
        Assert.Equal(8, finished.Trajectory!.ToolCalls);
        Assert.False(finished.Trajectory.Escalated);
        Assert.Equal(5, finished.Trajectory.RuleAt);
    }
}
