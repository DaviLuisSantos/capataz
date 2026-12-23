using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;
using static Capataz.Tests.CheckPipelineTests;

namespace Capataz.Tests;

public class CheckStepTests : IDisposable
{
    private const string Overlap = """[{"severity":"blocking","rule":"overlap","message":"boxes overlap","selector":".a","timeSeconds":3.2}]""";

    private const string OverlapAndFrozen = """[{"severity":"blocking","rule":"overlap","message":"boxes overlap","selector":".a","timeSeconds":3.2},{"severity":"blocking","rule":"motion_frozen","message":"nothing moves"}]""";

    private readonly TempDir _data = new("capataz-check-step");
    private readonly List<RepairedCommit> _tested = [];
    private readonly CancellationTokenSource _cts = new();
    private string? _undoing;
    private bool _cancelInRepair;
    private readonly List<(string To, string? Discarded)> _rolledBack = [];

    public void Dispose() => _data.Dispose();

    private static readonly CheckStage Geometry = new("geometry", "check-geometry", "integration", "findings-json", PromoteWarnings: ["canvas_overflow"]);

    private async Task<(CheckStepResult Result, List<RepairRequest> Requests, FakeRunner Runner)> RunAsync(
        Func<string, StageRun> answer, RepairOutcome? repaired = null, Func<RepairedCommit, VerificationResult>? test = null,
        Func<CheckStep, JobDelivery, Task<CheckStepResult>>? run = null, CheckStage? stage = null, Dictionary<string, string>? written = null,
        Func<int, RepairOutcome>? repair = null)
    {
        var runner = new FakeRunner((commit, _) => answer(commit)) { Written = written, Files = written?.Keys.ToList() ?? [] };
        var (pipeline, store) = await NewPipelineAsync(_data.Path, new FakeSource(stage ?? Geometry), runner);
        var requests = new List<RepairRequest>();
        var step = new CheckStep(pipeline, new BranchRepairs(
            (request, _) =>
            {
                requests.Add(request);
                if (_cancelInRepair)
                    _cts.Cancel();
                return Task.FromResult(repair?.Invoke(requests.Count) ?? repaired ?? new RepairOutcome(true, $"fix{requests.Count}", 1, 0, [], null, 0, 0, null));
            },
            (_, commit, _) =>
            {
                _tested.Add(commit);
                return Task.FromResult(test?.Invoke(commit));
            },
            (_, _, after, _) => Task.FromResult<IReadOnlyList<string>>(after == _undoing ? ["src/a.ts"] : []),
            (_, _, to, discarded) =>
            {
                _rolledBack.Add((to, discarded));
                return Task.FromResult(true);
            }), new RepairUndo(store, Build.ArtifactStore(new DataPaths(_data.Path), store), (_, _, _, result) => Task.FromResult(result)), Options.Create(new CapatazOptions()));
        var delivery = new JobDelivery("job", Job(_data.Path, "motion") with { TestCommand = "npm test" }, ["s1"], "prompt", "worker");

        var result = await (run?.Invoke(step, delivery) ?? step.RunAsync(delivery, "branch", "c1", _cts.Token));

        return (result, requests, runner);
    }

    [Fact]
    public async Task Blocking_findings_go_to_a_repair_and_the_stages_run_again()
    {
        var (result, requests, runner) = await RunAsync(commit => commit == "c1" ? Exit(1, Overlap) : Exit(0));

        Assert.Equal("fix1", result.Commit);
        var request = Assert.Single(requests);
        Assert.Equal(RepairKind.CheckFindings, request.Kind);
        Assert.Equal("check-geometry", request.VerifyCommand);
        Assert.Equal(["canvas_overflow"], request.PromoteWarnings);
        Assert.Equal(["[overlap] .a @ 3.2s: boxes overlap"], request.FailureOutputTail);
        Assert.Equal(["geometry", "geometry"], runner.Ran);
    }

    /// <summary>It has no command, so the engine can neither verify an attempt nor compare two of them: this step does, by auditing again.</summary>
    [Fact]
    public async Task An_invented_fact_goes_to_a_repair_with_no_command_and_the_audit_runs_again()
    {
        var (result, requests, _) = await RunAsync(_ => Exit(0), stage: CheckStage.Facts,
            written: new() { ["main.md"] = "sem contato", ["c1:main.md"] = "oi@aurora.com", ["fix1:main.md"] = "ola@aurora.com" });

        Assert.Equal("fix2", result.Commit);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal((RepairKind.CheckFindings, "", null), (r.Kind, r.VerifyCommand, r.FailedCheck)));
        Assert.Contains("oi@aurora.com", Assert.Single(requests[0].FailureOutputTail));
        Assert.Contains("ola@aurora.com", Assert.Single(requests[1].FailureOutputTail));
        Assert.True(Assert.Single(result.Stages!).Passed);
    }

    [Fact]
    public async Task The_accepted_round_comes_back_with_its_stages()
    {
        var (result, _, _) = await RunAsync(commit => commit == "c1" ? Exit(1, Overlap) : Exit(0));

        var stage = Assert.Single(result.Stages!);
        Assert.Equal(("geometry", true), (stage.Stage, stage.Passed));
    }

    [Fact]
    public async Task What_the_user_must_fix_for_a_repair_to_work_comes_with_the_failure()
    {
        var (result, _, _) = await RunAsync(_ => Exit(1, Overlap),
            new RepairOutcome(false, null, 1, 0, [], null, 0, 0, "needs_human", "original file changed during the run: big.bin"));

        Assert.Equal("checks failed and could not be repaired", result.FailureDetail);
        Assert.Equal("original file changed during the run: big.bin", result.Cause);
        Assert.Equal([("c1", null)], _rolledBack);
    }

    [Fact]
    public async Task A_repair_that_adds_a_blocking_finding_is_discarded_and_the_next_one_starts_from_the_best_commit()
    {
        var (result, requests, runner) = await RunAsync(commit => commit switch
        {
            "c1" => Exit(1, Overlap),
            "fix1" => Exit(1, OverlapAndFrozen),
            _ => Exit(0),
        });

        Assert.Equal("fix2", result.Commit);
        Assert.Equal([("c1", "fix1")], _rolledBack);
        Assert.Equal(
            ["[overlap] .a @ 3.2s: boxes overlap",
                "Previous repair attempt regressed: introduced 1 new blocking finding(s) (motion_frozen) in the geometry stage and was discarded. Its changes are not in this working copy."],
            requests[1].FailureOutputTail);
        Assert.Equal(3, runner.Ran.Count);
    }

    [Fact]
    public async Task A_repaired_commit_that_breaks_the_test_command_is_repaired_again_before_it_is_accepted()
    {
        var (result, requests, _) = await RunAsync(commit => commit == "c1" ? Exit(1, Overlap) : Exit(0),
            test: commit => new VerificationResult(commit.Commit != "fix1", 1, false, false, TimeSpan.Zero, ["1 failed"]));

        Assert.Equal("fix2", result.Commit);
        Assert.Equal((RepairKind.IntegrationTest, "npm test"), (requests[1].Kind, requests[1].VerifyCommand));
        Assert.Equal(["1 failed"], requests[1].FailureOutputTail);
        // The engine ran the stage's command on the first repair, and the test command itself on the second.
        Assert.Equal([("fix1", false), ("fix2", true)], _tested.Select(t => (t.Commit, t.Tested)));
    }

    [Fact]
    public async Task A_repair_of_the_tests_that_undoes_the_workers_change_is_refused_and_rolled_back()
    {
        _undoing = "fix2";

        var (result, _, _) = await RunAsync(commit => commit == "c1" ? Exit(1, Overlap) : Exit(0),
            test: commit => new VerificationResult(commit.Commit != "fix1", 1, false, false, TimeSpan.Zero, ["1 failed"]));

        Assert.Null(result.Commit);
        Assert.Contains("src/a.ts", result.FailureDetail);
        Assert.Equal([("fix1", "fix2")], _rolledBack);
    }

    [Fact]
    public void A_stage_that_ran_out_of_time_with_nothing_to_say_is_worse_than_one_with_findings()
    {
        static CheckScore Score(params CheckFinding[] findings) =>
            CheckScore.Of(new CheckRun(false, false, [new CheckFinished("geometry", false, 1, true, 0, findings, [])]));

        var found = Score(new CheckFinding("blocking", "a", ""), new CheckFinding("blocking", "b", ""));

        Assert.True(Score().CompareTo(found) < 0);
        Assert.True(Score(new CheckFinding("blocking", "output", "Killed")).CompareTo(found) < 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_failed_repair_left_stays_only_when_the_stages_agree_that_it_is_better(bool agree)
    {
        var left = agree ? """[{"severity":"warning","rule":"contrast","message":"low"}]""" : OverlapAndFrozen;

        var (result, requests, runner) = await RunAsync(commit => Exit(1, commit == "left" ? left : Overlap),
            new RepairOutcome(false, null, 2, 1, ["[contrast]: low"], null, 0, 0, "needs_human", BestCommit: "left"));

        Assert.Null(result.Commit);
        Assert.Single(requests);
        Assert.Equal(2, runner.Ran.Count);
        Assert.Equal(agree ? [] : [("c1", null)], _rolledBack);
        Assert.Equal([agree ? "[contrast]: low" : "[overlap] .a @ 3.2s: boxes overlap"], result.LastOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_after_a_repair_puts_the_branch_back_on_the_best_commit(bool inRepair)
    {
        _cancelInRepair = inRepair;

        var (result, _, _) = await RunAsync(commit => commit == "c1" ? Exit(1, Overlap) : Exit(0), test: _ =>
        {
            _cts.Cancel();
            return new VerificationResult(false, -1, false, true, TimeSpan.Zero, []);
        });

        Assert.True(result.Cancelled);
        Assert.Equal([("c1", null)], _rolledBack);
    }

    [Fact]
    public async Task A_cancel_in_the_repair_a_reviewer_asked_for_puts_the_branch_back_on_the_accepted_commit()
    {
        _cancelInRepair = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(_ => Exit(0), run: (step, delivery) => step.RepairAsync(
            delivery, "branch", new CheckStepResult("c1", false, null, []), RepairKind.VisualFeedback, ["glued words"], "failed", false, _cts.Token)));

        Assert.Equal([("c1", null)], _rolledBack);
    }

    private static readonly CheckStage Compile = new("compile", "typst compile", "integration", CheckStage.TypstParse);

    private static string TypstError(string message, params string[] places) =>
        string.Concat(places.Select(p => $"error: {message}\n  ┌─ C:\\verify\\0\\{p.Replace('/', '\\')}\n\n"));

    // A real document: the six errors of one part hid the two of a later one.
    private static readonly string Part3 = TypstError("expected content, found array", [.. new[] { 15, 22, 29, 36, 43, 50 }.Select(l => $"parts/03.typ:{l}:2")]);
    private static readonly string Part6 = TypstError("unclosed delimiter", "parts/06.typ:42:30") + TypstError("unknown variable: ferramentas", "parts/06.typ:42:48");

    private Task<(CheckStepResult Result, List<RepairRequest> Requests, FakeRunner Runner)> RunTypstAsync(params string[] afterEachRepair) =>
        RunAsync(commit => (commit == "c1" ? Part3 : afterEachRepair[int.Parse(commit["left".Length..]) - 1]) is { Length: > 0 } errors
                ? Exit(1, errors) : Exit(0),
            // The engine only takes for solved what compiles; the rest it leaves as its best commit.
            stage: Compile, written: new() { ["parts/3.typ"] = "", ["parts/03.typ"] = "", ["parts/06.typ"] = "" }, repair: n => n <= afterEachRepair.Length && afterEachRepair[n - 1].Length == 0
                ? new RepairOutcome(true, $"left{n}", 2, 1, [], null, 0, 0, null)
                : new RepairOutcome(false, null, 2, 1, [], null, 0, 0, "needs_human", BestCommit: $"left{n}"));

    [Fact]
    public async Task A_failed_repair_that_solved_every_error_and_uncovered_others_is_where_the_next_round_starts()
    {
        var (result, requests, runner) = await RunTypstAsync(Part6, "");

        Assert.Equal("left2", result.Commit);
        Assert.Empty(_rolledBack);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal((CheckStage.TypstParse, "compile"), (r.CheckParse, r.FailedCheck?.Stage)));
        Assert.Contains("parts/03.typ:15:2", Assert.Single(requests[0].FailureOutputTail));
        Assert.Equal(["[typst_error]: parts/06.typ:42:30: unclosed delimiter", "[typst_error]: parts/06.typ:42:48: unknown variable: ferramentas"],
            requests[1].FailureOutputTail);
        // c1, left1 and left2: a commit judged after the failed repair is not compiled again.
        Assert.Equal(3, runner.Ran.Count);
    }

    [Fact]
    public async Task Errors_that_always_uncover_others_stop_at_the_round_limit_with_the_last_ones()
    {
        var (result, requests, _) = await RunTypstAsync([.. Enumerable.Range(1, 9).Select(n => TypstError($"error {n}", $"parts/{n}.typ:1:1"))]);

        Assert.Null(result.Commit);
        Assert.Equal(3, requests.Count);
        Assert.Equal(["[typst_error]: parts/3.typ:1:1: error 3"], result.LastOutput);
        Assert.Empty(_rolledBack);
    }

    [Fact]
    public async Task Errors_solved_before_that_come_back_end_the_repair_at_the_commit_that_had_solved_them()
    {
        var (result, requests, _) = await RunTypstAsync(Part6, Part3);

        Assert.Null(result.Commit);
        Assert.Equal(2, requests.Count);
        Assert.Equal([("left1", null)], _rolledBack);
        Assert.Contains("parts/06.typ", result.LastOutput[0]);
    }

    [Theory]
    [InlineData("parts/03.typ:19:2")]
    [InlineData("parts/03.typ:19:2", "parts/06.typ:1:1")]
    public async Task An_error_that_only_moved_is_not_solved(params string[] places)
    {
        var (result, requests, _) = await RunTypstAsync(TypstError("expected content, found array", places));

        Assert.Null(result.Commit);
        Assert.Single(requests);
        Assert.Equal([("c1", null)], _rolledBack);
    }

    /// <summary>A stage that reports everything at once hides nothing: there more findings, even if all new, are a worse commit.</summary>
    [Fact]
    public void Only_a_stage_that_stops_at_the_first_errors_has_a_next_layer()
    {
        static CheckRun Run(string rule, params string[] messages) =>
            new(false, false, [new CheckFinished("s", false, 1, false, 0, [.. messages.Select(m => new CheckFinding("blocking", rule, m))], [])]);

        Assert.True(CheckScore.Compare(Run("typst_error", "a"), Run("typst_error", "b", "c"), new HashSet<string>()) > 0);
        Assert.True(CheckScore.Compare(Run("overlap", "a"), Run("motion_frozen", "b", "c"), new HashSet<string>()) < 0);
    }

    [Fact]
    public async Task After_the_round_limit_the_step_fails_with_the_last_findings()
    {
        var (result, requests, runner) = await RunAsync(_ => Exit(1, Overlap));

        Assert.Null(result.Commit);
        Assert.False(result.Cancelled);
        Assert.Equal("checks failed and could not be repaired", result.FailureDetail);
        Assert.Equal(["[overlap] .a @ 3.2s: boxes overlap"], result.LastOutput);
        Assert.Equal(3, requests.Count);
        Assert.Equal(4, runner.Ran.Count);
    }
}
