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

        Assert.All(typst, s => Assert.Contains("typst compile", s.Command));
        Assert.All(typst, s => Assert.Contains("\"main.typ\"", s.Command));
        Assert.All(marp, s => Assert.Contains("marp-cli", s.Command));
        Assert.All(marp, s => Assert.Contains("\"aula.md\"", s.Command));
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

    [Fact]
    public void A_single_subtask_document_needs_no_contract()
    {
        Assert.Null(Kind.ContractOf(1));
        Assert.Contains("DESIGN.md", Kind.ContractOf(3)!);
    }
}
