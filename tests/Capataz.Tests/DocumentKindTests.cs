using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Kinds;

namespace Capataz.Tests;

public class DocumentKindTests
{
    private const string Deck = "---\r\nmarp: true\r\n---\r\n# Oi\r\n";

    private static readonly KindDefinition Kind = new KindRegistry().Resolve(JobKinds.Document, null);

    private static Task<IReadOnlyList<CheckStage>> Stages(params (string Path, string Text)[] files) =>
        new KindStageSource(Microsoft.Extensions.Options.Options.Create(new CapatazOptions())).StagesAsync(Kind, null,
            (path, _) => Task.FromResult<string?>(files.First(f => f.Path == path).Text), default,
            _ => Task.FromResult<IReadOnlyList<string>>(files.Select(f => f.Path).ToList()));

    [Fact]
    public async Task A_typ_file_selects_typst_and_a_marp_markdown_selects_marp()
    {
        var typst = await Stages(("main.typ", "= Oi"), ("README.md", "# leia"), ("parts/a.typ", ""));
        var marp = await Stages(("aula.md", Deck), ("README.md", "# leia"));

        Assert.All(typst.Where(s => s.Id != "facts"), s => Assert.Contains("typst compile", s.Command));
        Assert.All(typst.Where(s => s.Id != "facts"), s => Assert.Contains("\"main.typ\"", s.Command));
        Assert.All(marp.Where(s => s.Id != "facts"), s => Assert.Contains("marp-cli", s.Command));
        Assert.All(marp.Where(s => s.Id != "facts"), s => Assert.Contains("\"aula.md\"", s.Command));
    }

    [Fact]
    public async Task The_facts_are_audited_after_the_document_compiles_and_not_at_all_when_it_is_off()
    {
        var on = await Stages(("main.typ", "= Oi"));
        var options = new CapatazOptions();
        options.Checks.FactualAudit.Enabled = false;
        var off = await new KindStageSource(Microsoft.Extensions.Options.Options.Create(options)).StagesAsync(Kind, null,
            (_, _) => Task.FromResult<string?>("= Oi"), default, _ => Task.FromResult<IReadOnlyList<string>>(["main.typ"]));

        Assert.Equal(["compile", "pages", "facts"], on.Where(s => s.When == "integration").Select(s => s.Id));
        Assert.DoesNotContain(off, s => s.Id == "facts");
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("a&calc.typ")]
    [InlineData("a.typ|b.typ")]
    public async Task A_document_with_no_usable_entry_file_fails_before_running_an_engine(string names)
    {
        var stages = await Stages(names.Split('|').Select(n => (n, "texto")).ToArray());

        Assert.Equal("setup", Assert.Single(stages).Id);
    }

    [Fact]
    public async Task Pages_are_collected_as_previews_and_the_pdf_as_final()
    {
        var stages = await Stages(("main.typ", "= Oi"));

        Assert.Equal(["out/.capataz/pages/**"], stages.Single(s => s.Id == "pages").Collect!);
        Assert.Equal(["out/**/*.pdf"], stages.Single(s => s.When == "final").Collect!);
        Assert.Contains(Kind.Outputs, o => o.Glob == "out/.capataz/pages/**" && o.Role == ArtifactRoles.Preview);
        Assert.Contains(Kind.Outputs, o => o.Glob == "out/**/*.pdf" && o.Role == ArtifactRoles.Final);
    }

    /// <summary>"R$ 2.700,00" opens a formula in Typst, and the document does not compile.</summary>
    [Fact]
    public void The_workers_of_a_typst_document_are_told_to_escape_the_dollar_sign()
    {
        var rule = Assert.Single(Kind.WorkerRules!.Split('\n'), l => l.Contains(@"\$"));

        Assert.StartsWith("- In a Typst document,", rule);
        Assert.Contains(@"R\$ 2.700,00", rule);
    }

    [Fact]
    public void Gaps_and_contradictions_of_the_sources_are_in_the_rules_and_in_the_rubric()
    {
        Assert.Contains(DeclaredGaps.WriterRule, Kind.WorkerRules);
        Assert.Contains(DeclaredGaps.ContradictionRule, Kind.WorkerRules);
        Assert.Contains(DeclaredGaps.ReviewChannelRule, Kind.VisualRubric);
        Assert.Contains(DeclaredGaps.ReviewContradictionRule, Kind.VisualRubric);
    }

    [Fact]
    public void A_single_subtask_document_needs_no_contract()
    {
        Assert.Null(Kind.ContractOf(1));
        Assert.Contains("DESIGN.md", Kind.ContractOf(3)!);
    }
}
