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

    private static Task<IReadOnlyList<CheckStage>> StagesAsync(string kind, Dictionary<string, string> files, CapatazOptions? options = null) =>
        new KindStageSource(Options.Create(options ?? new CapatazOptions())).StagesAsync(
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

        Assert.Equal(["types", "stills"], stages.Where(s => s.When == "integration").Select(s => s.Id));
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
    public async Task The_hyperframes_geometry_stage_promotes_the_configured_warnings()
    {
        var files = new Dictionary<string, string>
        {
            ["package.json"] = HyperFramesPackage,
            ["timeline.json"] = """{"fps":30,"width":1920,"height":1080,"scenes":[{"id":"intro","start":0,"duration":2}]}""",
        };

        var options = new CapatazOptions();
        options.Checks.PromoteWarnings = ["contrast"];

        var geometry = (await StagesAsync("motion", files, options)).Single(s => s.Id == "geometry");

        Assert.Equal(["contrast"], geometry.PromoteWarnings);
    }

    [Fact]
    public async Task A_code_kind_has_no_stages() => Assert.Empty(await StagesAsync("code", new()));

    [Fact]
    public async Task A_draft_timeline_gives_no_stage_to_check()
    {
        const string draft = """
            {"fps":30,"width":1920,"height":1080,"scenes":[{"id":"intro","anchors":["s1"]}]}
            """;

        Assert.Empty(await StagesAsync("motion", new() { ["package.json"] = HyperFramesPackage, ["timeline.json"] = draft }));
    }

    [Fact]
    public void Remotion_narrates_with_a_pinned_hyperframes_cli()
    {
        var commands = new RemotionEngine().NarrationCommands("pf_dora", "pt");

        var speak = Assert.Single(commands, c => c.Arguments.Contains("tts"));
        Assert.Equal(["--yes", $"hyperframes@{RemotionEngine.NarrationCliVersion}", "tts"], speak.Arguments.Take(3));
        Assert.Equal("pt-br", speak.Arguments[^1]);
        var align = Assert.Single(commands, c => c.Arguments.Contains("transcribe"));
        Assert.Contains("pt", align.Arguments);
    }
}
