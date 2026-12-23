using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;
using static Capataz.Tests.CheckPipelineTests;

namespace Capataz.Tests;

public class CheckStepTests : IDisposable
{
    private const string Overlap = """[{"severity":"blocking","rule":"overlap","message":"boxes overlap","selector":".a","timeSeconds":3.2}]""";

    private readonly TempDir _data = new("capataz-check-step");

    public void Dispose() => _data.Dispose();

    private static readonly CheckStage Geometry = new("geometry", "check-geometry", "integration", "findings-json");

    private async Task<(CheckStepResult Result, List<RepairRequest> Requests, FakeRunner Runner)> RunAsync(
        Func<string, StageRun> answer, RepairOutcome? repaired = null)
    {
        var runner = new FakeRunner((commit, _) => answer(commit));
        var (pipeline, _) = await NewPipelineAsync(_data.Path, new FakeSource(Geometry), runner);
        var requests = new List<RepairRequest>();
        var step = new CheckStep(pipeline, (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(repaired ?? new RepairOutcome(true, $"fix{requests.Count}", 1, 0, [], null, 0, 0, null));
        }, Options.Create(new CapatazOptions()));
        var delivery = new JobDelivery("job", Job(_data.Path, "motion"), ["s1"], "prompt", "worker");

        var result = await step.RunAsync(delivery, "branch", "c1", CancellationToken.None);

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
        Assert.Equal(["[overlap] .a @ 3.2s: boxes overlap"], request.FailureOutputTail);
        Assert.Equal(["geometry", "geometry"], runner.Ran);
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
