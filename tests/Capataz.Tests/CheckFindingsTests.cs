using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class CheckFindingsTests
{
    [Theory]
    [InlineData("""{"findings":[{"Severity":"blocking","RULE":"overlap","message":"m","extra":1}]}""")]
    [InlineData("""[{"severity":"blocking","rule":"overlap","message":"m"}]""")]
    [InlineData("starting\n{\"severity\":\"blocking\",\"rule\":\"overlap\",\"message\":\"m\"}\ndone")]
    public void Findings_json_is_parsed_from_three_shapes(string stdout)
    {
        var finding = Assert.Single(CheckFindings.Parse(stdout));

        Assert.Equal(new CheckFinding("blocking", "overlap", "m"), finding);
    }

    /// <summary>Cut from a report of hyperframes 0.10.63: the findings are in one section per kind of check.</summary>
    [Fact]
    public void The_report_of_hyperframes_is_read_section_by_section()
    {
        var findings = CheckFindings.Parse("""
            {"ok":false,"strict":true,
             "lint":{"ok":true,"findings":[{"code":"nested","severity":"warning","message":"m1","selector":"#a",
               "sourceFile":"C:\\w\\stage-1\\index.html","bbox":{"x":0,"y":0,"width":0,"height":0}}]},
             "layout":{"ok":false,"findings":[{"code":"text_box_overflow","severity":"error","time":3.8,"selector":"span.headline",
               "message":"Text extends outside its box.","rect":{"left":775.48,"top":438.29,"right":1144.52,"bottom":529.29,"width":369.04,"height":91},
               "fixHint":"Increase the height to 148px."}]},
             "audio":{"findings":[{"code":"audio_none","severity":"info","message":"m3","sourceFile":"index.html","time":0}]},
             "snapshots":{"enabled":false}}
            """);

        Assert.Equal(
        [
            new CheckFinding("warning", "nested", "m1", "index.html", "#a"),
            new CheckFinding("blocking", "text_box_overflow", "Text extends outside its box. Increase the height to 148px.",
                null, "span.headline", 3.8, 775, 438, 369, 91),
            new CheckFinding("note", "audio_none", "m3", "index.html", TimeSeconds: 0),
        ], findings);
    }

    [Fact]
    public void An_unknown_severity_becomes_a_note()
    {
        var finding = Assert.Single(CheckFindings.Parse("""[{"severity":"fatal","rule":"r","message":"m"}]"""));

        Assert.Equal("note", finding.Severity);
    }

    [Fact]
    public void Output_that_is_not_json_is_one_blocking_finding()
    {
        var stdout = string.Join('\n', Enumerable.Range(1, 25).Select(i => $"line {i}"));

        var finding = Assert.Single(CheckFindings.Parse(stdout));

        Assert.Equal(("blocking", "output"), (finding.Severity, finding.Rule));
        Assert.StartsWith("line 6\n", finding.Message);
        Assert.EndsWith("line 25", finding.Message);
        Assert.Empty(CheckFindings.Parse(""));
    }

    [Fact]
    public void A_finding_is_formatted_with_rule_selector_and_time()
    {
        var lines = CheckFindings.Format([new CheckFinding("blocking", "overlap", "text is covered", Selector: ".title", TimeSeconds: 3.2)]);

        Assert.Equal("[overlap] .title @ 3.2s: text is covered", Assert.Single(lines));
    }
}
