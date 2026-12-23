using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using static Capataz.Tests.CheckPipelineTests;

namespace Capataz.Tests;

public sealed class HyperFramesFindingsTests
{
    private const string Index = """
        <html><head><style>* { margin: 0; padding: 0; box-sizing: border-box; } #root { position: relative; width: 1920px; height: 1080px; }</style></head>
        <body><div id="root" data-composition-id="main" data-width="1920" data-height="1080"><div id="glow"></div>
        <div id="intro-scene" class="clip" data-composition-id="intro" data-composition-src="compositions/intro.html" data-start="0" data-duration="4"></div></div></body></html>
        """;

    private const string Centered = "display: flex; align-items: center; justify-content: center;";

    private static Dictionary<string, string> Film(string css, string body) => new()
    {
        ["index.html"] = Index,
        ["compositions/intro.html"] = $$"""
            <template id="intro-template"><div id="root" data-composition-id="intro" data-width="1920" data-height="1080">
            <style>#root { width: 1920px; height: 1080px; } /* 6% { */ {{css}}</style>{{body}}<script>var a = "<div>";</script></div></template>
            """,
    };

    private static async Task<IReadOnlyList<CheckFinding>> RefineAsync(Dictionary<string, string> files, params CheckFinding[] found) =>
        HyperFramesFindings.Refine(found, await ScenePages.ReadAsync(path => Task.FromResult(files.GetValueOrDefault(path))));

    private const string Stage = """<div id="stage" class="clip" data-start="0" data-duration="4"><h1 id="title">Capataz</h1></div>""";

    [Theory]
    [InlineData("#stage { " + Centered + " padding: 6%; }", Stage, "height: 1080px")]
    [InlineData("#stage { display: grid; place-items: center; }", Stage, "height: 1080px")]
    [InlineData("#stage { position: absolute; top: 0; left: 0; " + Centered + " }", Stage, "width: 1920px; height: 1080px")]
    // Two scenes of one file, one after the other, and a box between the root and the container.
    [InlineData("#stage { " + Centered + " }", Stage + """<div class="clip" data-start="4" data-duration="2"><p>Next</p></div>""", "height: 1080px")]
    [InlineData("#stage { " + Centered + " }", "<div>" + Stage + "</div>", "height: 1080px")]
    public async Task A_container_that_centers_in_a_box_with_no_size_blocks_and_the_message_says_what_to_set(string css, string body, string set)
    {
        var finding = Assert.Single(await RefineAsync(Film(css, body)));

        Assert.Equal(("blocking", "scene_container_collapsed", "#stage", "compositions/intro.html"),
            (finding.Severity, finding.Rule, finding.Selector, finding.File));
        Assert.Contains($"On #stage set {set}; box-sizing", finding.Message);
    }

    [Theory]
    [InlineData("#stage { " + Centered + " width: 1920px; height: 1080px; }", Stage)]
    [InlineData("#stage { position: absolute; inset: 0; " + Centered + " }", Stage)]
    // The parent places it, a lower third, a top title pushed down, a panel, a row that is not centered in both directions.
    [InlineData("#root { " + Centered + " } #stage { " + Centered + " }", Stage)]
    [InlineData("#stage { position: absolute; left: 0; bottom: 80px; " + Centered + " }", Stage)]
    [InlineData("#stage { margin-top: 120px; " + Centered + " }", Stage)]
    [InlineData("#stage { width: 600px; " + Centered + " }", Stage)]
    [InlineData("#stage { background: #123; " + Centered + " }", Stage)]
    [InlineData("#stage { display: flex; align-items: center; }", Stage)]
    // A data scene: the row shares the scene with a header, or holds a chart that takes most of the frame.
    [InlineData("#stage { " + Centered + " }", "<h2>Sales</h2>" + Stage)]
    [InlineData("#stage { " + Centered + " } #title { height: 800px; }", Stage)]
    public async Task A_place_chosen_on_purpose_and_a_box_with_a_size_are_not_reported(string css, string body) =>
        Assert.Empty(await RefineAsync(Film(css, body)));

    [Theory]
    [InlineData("<div id=\"bars\"></div>", 0, 0, "warning")]
    [InlineData("<div id=\"bars\">Text</div>", 0, 0, "blocking")]
    [InlineData("<div id=\"bars\" style=\"background: red\"></div>", 0, 0, "blocking")]
    [InlineData("<div id=\"bars\"></div>", 2, 1, "blocking")]
    public async Task Only_a_tie_with_an_empty_container_is_let_off(string body, int first, int second, string severity)
    {
        var order = new CheckFinding("blocking", "motion_out_of_order",
            $"#title should appear before #bars, but #title appears at {first}s and #bars at {second}s \u2014 reorder the entrances");

        Assert.Equal(severity, Assert.Single(await RefineAsync(Film("", "<h1 id=\"title\">Sales</h1>" + body), order)).Severity);
    }

    [Theory]
    [InlineData(true, "blocking")]
    [InlineData(false, "note")]
    public async Task A_silent_film_blocks_only_when_a_voice_was_asked_for(bool narrated, string severity)
    {
        var silent = new CheckFinding("note", "audio_none", "The film has no sound: no clip in it plays audio.");

        Assert.Equal(severity, Assert.Single(HyperFramesFindings.Refine([silent], await ScenePages.ReadAsync(_ => Task.FromResult<string?>(null)), narrated)).Severity);
    }

    [Theory]
    [InlineData("#stage { width: 1920px; height: 1080px; }", 1, true)]
    [InlineData("#stage { " + Centered + " }", 0, false)]
    public async Task The_geometry_stage_reads_the_film_and_does_not_fail_for_an_excused_finding(string css, int exit, bool passes)
    {
        using var data = new Support.TempDir("capataz-hyperframes-findings");
        const string report = """
            {"ok":false,"motion":{"findings":[{"severity":"error","code":"motion_out_of_order","message":"#title should appear before #bars, but #title appears at 0s and #bars at 0s"}]}}
            """;
        var runner = new FakeRunner((_, _) => Exit(exit, exit == 0 ? """{"ok":true,"motion":{"findings":[]}}""" : report))
            { Written = Film(css, Stage + "<div id=\"bars\" style=\"position: absolute\"></div>") };
        var (pipeline, _) = await NewPipelineAsync(data.Path,
            new FakeSource(new CheckStage("geometry", "geometry", "integration", CheckStage.HyperFramesParse)), runner);

        Assert.Equal(passes, (await pipeline.RunAsync("job", Job(data.Path, "motion"), "integration", "c1", CancellationToken.None)).Passed);
    }
}
