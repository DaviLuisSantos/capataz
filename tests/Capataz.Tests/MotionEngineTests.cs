using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class MotionEngineTests
{
    private const string HyperFramesPackage = """{"dependencies":{"hyperframes":"0.10.0"}}""";

    private static Task<IReadOnlyList<CheckStage>> StagesAsync(string kind, Dictionary<string, string> files) =>
        new KindStageSource(Options.Create(new CapatazOptions())).StagesAsync(
            new KindRegistry().Resolve(kind, null), null,
            (path, _) => Task.FromResult(files.GetValueOrDefault(path)), CancellationToken.None);

    [Fact]
    public void A_package_with_hyperframes_is_detected_as_hyperframes()
    {
        Assert.Equal("hyperframes", EngineDetector.Detect(HyperFramesPackage, null));
        Assert.Equal("remotion", EngineDetector.Detect("""{"devDependencies":{"remotion":"4.0.0"}}""", null));
        Assert.Null(EngineDetector.Detect("""{"dependencies":{"react":"19.0.0"}}""", null));
    }

    [Fact]
    public void The_repo_config_engine_wins_over_detection()
    {
        var repo = new RepoConfig(null, null, null, Engine: "remotion");

        Assert.Equal("remotion", EngineDetector.Detect(HyperFramesPackage, repo));
    }

    [Fact]
    public void Remotion_stills_are_one_render_with_a_frame_list()
    {
        FrameSample[] samples = [new(0, 0, "intro", "first"), new(9, 0.3, "intro", "start"), new(45, 1.5, "intro", "middle")];

        var stages = new RemotionEngine().Stages(new MotionProject("Main", "src/index.ts"), samples, 0.5);

        var stills = Assert.Single(stages, s => s.Id == "stills");
        Assert.Equal(
            "npx remotion render Main out/.capataz/frames --sequence --frames=0,9,45 --scale=0.5 --image-format=jpeg",
            stills.Command);
    }

    [Fact]
    public async Task A_motion_commit_without_an_engine_gets_one_failing_setup_stage()
    {
        var stage = Assert.Single(await StagesAsync("motion", new() { ["package.json"] = "{}" }));

        Assert.Equal(("setup", "integration", true), (stage.Id, stage.When, stage.Blocking));
        Assert.StartsWith("node -e ", stage.Command);
        Assert.Contains("process.exit(1)", stage.Command);
    }

    [Fact]
    public async Task A_code_kind_has_no_stages() => Assert.Empty(await StagesAsync("code", new()));
}
