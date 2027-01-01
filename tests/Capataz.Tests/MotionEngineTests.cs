using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Media;
using Capataz.Tests.Support;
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

    private static Task<IReadOnlyList<CheckStage>> SceneStages(string props = "data/input.json", string scene = "body",
        string composition = "PfVideo", string json = "{}")
    {
        var files = new Dictionary<string,string>
        {
            ["package.json"] = """{"dependencies":{"remotion":"4.0.550"}}""",
            ["timeline.json"] = """{"fps":30,"width":640,"height":360,"scenes":[{"id":"intro","start":0,"duration":2},{"id":"body","start":2,"duration":3},{"id":"end","start":5,"duration":1}]}""",
            ["data/input.json"] = json,
        };
        var config = new RepoConfig(null, null, null, Remotion: new(composition, props, scene));
        return new KindStageSource(Options.Create(new CapatazOptions())).StagesAsync(
            new KindRegistry().Resolve("motion", config), config,
            (path, _) => Task.FromResult(files.GetValueOrDefault(path)), default);
    }

    [Fact]
    public async Task One_composition_and_props_for_geometry_scene_and_full_delivery()
    {
        var stages = await SceneStages(json: """{"slug":"amostra"}""");
        var frames = stages.Single(s => s.Id == "geometry").Frames!;
        Assert.Equal("data/input.json", frames.PropsFile);
        Assert.Equal(30d, frames.Fps);
        Assert.Equal(180, frames.DurationInFrames);
        var preview = stages.Single(s => s.Id == "scene-preview");
        Assert.Contains("--frames=45-164", preview.Command);
        Assert.Equal("integration", preview.When);
        foreach (var stage in stages.Where(s => s.Id is "scene-preview" or "render" or "stills"))
        {
            Assert.Contains("render PfVideo ", stage.Command);
            Assert.Contains("--props=data/input.json", stage.Command);
        }
        var final = Assert.Single(stages, s => s.When == "final");
        Assert.DoesNotContain("--frames", final.Command);
        Assert.Equal(["out/video.mp4"], final.Collect);
        Assert.Contains("--frames=0-74", (await SceneStages(scene: "intro")).Single(s => s.Id == "scene-preview").Command);
        Assert.Contains("--frames=135-179", (await SceneStages(scene: "end")).Single(s => s.Id == "scene-preview").Command);
    }

    [Theory]
    [InlineData("../outside.json", "body", "Main", "{}")]
    [InlineData("data/x&start.json", "body", "Main", "{}")]
    [InlineData("missing.json", "body", "Main", "{}")]
    [InlineData("data/input.json", "missing", "Main", "{}")]
    [InlineData("data/input.json", "body", "x;echo", "{}")]
    [InlineData("data/input.json", "body", "Main", "[]")]
    [InlineData("data/input.json", "body", "Main", "{")]
    public async Task Invalid_inputs_fail_before_any_render(string path, string scene, string composition, string json)
    {
        Assert.Equal("setup", Assert.Single(await SceneStages(path, scene, composition, json)).Id);
    }

    [Fact]
    public void Remotion_stills_are_one_render_with_a_frame_list()
    {
        FrameSample[] samples = [new(0, 0, "intro", "first"), new(9, 0.3, "intro", "start"), new(45, 1.5, "intro", "middle")];

        var stages = new RemotionEngine().Stages(new MotionProject("Main", "src/index.ts", 1920, 1080), samples, 0.5);

        Assert.Equal(["types", "geometry", "stills"], stages.Where(s => s.When == "integration").Select(s => s.Id));
        var stills = Assert.Single(stages, s => s.Id == "stills");
        Assert.Equal(
            "npx remotion render Main out/.capataz/frames --sequence --frames=0,9,45 --scale=0.5 --image-format=jpeg",
            stills.Command);
    }

    [Fact]
    public async Task A_remotion_project_with_three_gets_an_opengl_renderer_in_every_stage_that_opens_the_browser()
    {
        const string timeline = """{"fps":30,"width":1920,"height":1080,"scenes":[{"id":"a","start":0,"duration":2}]}""";
        var files = new Dictionary<string, string>
        {
            ["package.json"] = """{"dependencies":{"remotion":"4.0.0","@remotion/three":"4.0.0"}}""",
            ["timeline.json"] = timeline,
            ["remotion.config.ts"] = "Config.setChromiumOpenGlRenderer(\"swangle\");",
        };

        var stages = await StagesAsync("motion", files);

        Assert.All(stages.Where(s => s.Id is "stills" or "render"), s => Assert.EndsWith(" --gl=swangle", s.Command));
        Assert.EndsWith(" .capataz/frames.json swangle", stages.Single(s => s.Id == "geometry").Command);
        Assert.NotNull(RemotionEngine.OpenGlOf(files["package.json"], null));
        Assert.Null(RemotionEngine.OpenGlOf("""{"dependencies":{"remotion":"4.0.0"}}""", "// Config.setChromiumOpenGlRenderer(\"angle\")"));
    }

    [Fact]
    public void Only_a_worker_told_to_look_at_its_scene_gets_the_script_out_of_the_commits()
    {
        using var dir = new TempDir("capataz-look");
        File.WriteAllText(Path.Combine(dir.Path, "package.json"), """{"dependencies":{"remotion":"4.0.0","three":"0.187.0"}}""");
        var script = Path.Combine(dir.Path, RemotionEngine.LookScriptPath);

        RemotionEngine.GiveLook("Write the scene", dir.Path);
        Assert.False(File.Exists(script));

        RemotionEngine.GiveLook(new KindRegistry().Resolve("motion", null).WorkerRules!, dir.Path);
        Assert.Contains("const GL = '", File.ReadAllText(script), StringComparison.Ordinal);
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(Path.GetDirectoryName(script)!, ".gitignore")));
    }

    [Fact]
    public void Remotion_geometry_stage_runs_before_stills_and_reports_json()
    {
        FrameSample[] samples = [new(0, 0, "intro", "first"), new(45, 1.5, "intro", "middle")];

        var stages = new RemotionEngine().Stages(new MotionProject("Main", "src/index.ts", 1920, 1080), samples, 0.5);
        var integration = stages.Where(s => s.When == "integration").ToList();
        var geometryIndex = integration.FindIndex(s => s.Id == "geometry");
        var stillsIndex = integration.FindIndex(s => s.Id == "stills");

        Assert.True(geometryIndex >= 0 && stillsIndex > geometryIndex);
        var geometry = integration[geometryIndex];
        Assert.Equal("integration", geometry.When);
        Assert.True(geometry.ReportsJson);
        Assert.Equal("findings-json", geometry.Parse);
        Assert.Equal("node .capataz/remotion-geometry.mjs Main .capataz/frames.json", geometry.Command);
        Assert.NotNull(geometry.Frames);
        Assert.Equal((1920, 1080), (geometry.Frames!.Width, geometry.Frames.Height));
        Assert.Equal(FramePlan.Denser(samples), geometry.Frames.Samples);
    }

    [Fact]
    public void Remotion_geometry_script_is_embedded_in_core_assembly()
    {
        var script = CheckPipeline.ReadRemotionGeometryScript();

        Assert.Contains("@remotion/renderer", script);
        Assert.Contains("selectComposition", script);
        Assert.Contains("openBrowser", script);
        Assert.Contains("renderStill", script);
        Assert.Contains("overflow", script);
        Assert.Contains("clipped", script);
        Assert.Contains("overlap", script);
        Assert.Contains("text_below_floor", script);
        Assert.Contains("contrast", script);
    }

    [Fact]
    public async Task CheckPipeline_materializes_remotion_geometry_script_and_frames_before_running()
    {
        using var data = new TempDir("capataz-remotion-geom");
        FrameSample[] samples = [new(0, 0, "intro", "first"), new(45, 1.5, "intro", "middle")];
        var stageFrames = new StageFrames(samples, 1920, 1080);

        var worktree = Path.Combine(data.Path, "wt");
        CheckPipeline.MaterializeRemotionGeometry(worktree, stageFrames);

        var scriptPath = Path.Combine(worktree, ".capataz", "remotion-geometry.mjs");
        var framesPath = Path.Combine(worktree, ".capataz", "frames.json");
        Assert.True(File.Exists(scriptPath));
        Assert.Equal(CheckPipeline.ReadRemotionGeometryScript(), File.ReadAllText(scriptPath));
        using (var doc = JsonDocument.Parse(File.ReadAllText(framesPath)))
        {
            Assert.Equal(1920, doc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(1080, doc.RootElement.GetProperty("height").GetInt32());
            var serializedSamples = doc.RootElement.GetProperty("samples").EnumerateArray().ToList();
            Assert.Equal([0, 45], serializedSamples.Select(s => s.GetProperty("frame").GetInt32()));
            Assert.Equal(["intro", "intro"], serializedSamples.Select(s => s.GetProperty("sceneId").GetString()));
        }

        var geometryStage = new RemotionEngine()
            .Stages(new MotionProject("Main", "src/index.ts", 1920, 1080), samples, 0.5)
            .Single(s => s.Id == "geometry");
        CheckStage? executedStage = null;
        var runner = new CheckPipelineTests.FakeRunner((_, stage) =>
        {
            executedStage = stage;
            return CheckPipelineTests.Exit(0, """{"findings":[{"severity":"blocking","rule":"overflow","message":"title overflows"}]}""");
        });
        var (pipeline, store) = await CheckPipelineTests.NewPipelineAsync(
            data.Path, new CheckPipelineTests.FakeSource(geometryStage), runner);

        var run = await pipeline.RunAsync("job", CheckPipelineTests.Job(data.Path, "motion"), "integration", "c1", CancellationToken.None);

        Assert.False(run.Passed);
        Assert.NotNull(executedStage);
        Assert.StartsWith("node -e \"", executedStage!.Command);
        Assert.EndsWith("&& node .capataz/remotion-geometry.mjs Main .capataz/frames.json", executedStage.Command);
        Assert.Contains(".capataz/remotion-geometry.mjs", executedStage.Command);
        Assert.Contains(".capataz/frames.json", executedStage.Command);

        var events = await store.ReadJobAsync("job", 0, CancellationToken.None);
        var started = events.Single(e => e.Type == JobEventTypes.CheckStarted).GetPayload<CheckStarted>();
        Assert.Equal("node .capataz/remotion-geometry.mjs Main .capataz/frames.json", started.Command);
        var finding = Assert.Single(Assert.Single(run.Stages).Findings);
        Assert.Equal(("blocking", "overflow"), (finding.Severity, finding.Rule));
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
