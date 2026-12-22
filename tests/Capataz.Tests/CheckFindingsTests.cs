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
