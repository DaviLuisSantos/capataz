using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;

namespace Capataz.Tests;

public class GeneralKindTests
{
    private static readonly KindDefinition Kind = new KindRegistry().Resolve(JobKinds.General, null);

    private static string[] Rules(string path, string content, params string[] files) =>
        [.. GeneralValidator.Run([new AuditedText(path, content)], [new OutputSpec("**/*", ArtifactRoles.Final)], files.Contains).Select(f => f.Rule)];

    [Fact]
    public async Task The_structure_is_checked_before_the_facts_and_only_a_split_plan_needs_the_brief()
    {
        var options = new CapatazOptions();
        Task<IReadOnlyList<CheckStage>> Stages() => new KindStageSource(Microsoft.Extensions.Options.Options.Create(options))
            .StagesAsync(Kind, null, (_, _) => Task.FromResult<string?>(null), default);

        Assert.Equal(["outputs", "facts"], (await Stages()).Select(s => s.Id));
        options.Checks.FactualAudit.Enabled = false;
        Assert.Equal(["outputs"], (await Stages()).Select(s => s.Id));
        Assert.Null(Kind.ContractOf(1));
        Assert.Equal(["BRIEF.md"], Kind.ContractOf(3)!);
        Assert.NotNull(options.Kinds.For("general"));
    }

    [Theory]
    [InlineData("out/a.md", "# Oi", null)]
    [InlineData("out/sub/a.CSV", "a,b\n1,2", null)]
    [InlineData("out/a.txt", " \r\n", GeneralValidator.EmptyRule)]
    [InlineData("out/a.html", "\uFEFF", GeneralValidator.EmptyRule)]
    [InlineData("notas.md", "# Oi", GeneralValidator.MissingRule)]
    [InlineData("out/.capataz/a.md", "# Oi", GeneralValidator.MissingRule)]
    public void Something_has_to_be_delivered_and_have_content(string path, string content, string? rule) =>
        Assert.Equal(rule, GeneralValidator.Run([new AuditedText(path, content)], Kind.Outputs, _ => true).SingleOrDefault()?.Rule);

    [Fact]
    public void A_preview_alone_is_not_the_delivery_and_an_output_of_any_extension_is()
    {
        OutputSpec[] outputs = [new("saida/*.log", ArtifactRoles.Final), new("previa/*", ArtifactRoles.Preview)];

        Assert.Empty(GeneralValidator.Run([new AuditedText("saida/a.log", "x")], outputs, _ => true));
        var finding = Assert.Single(GeneralValidator.Run([new AuditedText("previa/a.md", "x")], outputs, _ => true));
        Assert.Equal(GeneralValidator.MissingRule, finding.Rule);
        Assert.Contains("saida/*.log", finding.Message);
    }

    [Theory]
    [InlineData("\uFEFF{\"a\": [1, 2]}", true)]
    [InlineData("3", true)]
    [InlineData("{\"a\": 1,}", false)]
    [InlineData("{\n// nota\n\"a\": 1}", false)]
    [InlineData("```json\n{}\n```", false)]
    public void Json_has_to_parse(string content, bool valid) =>
        Assert.Equal(valid ? [] : [GeneralValidator.JsonRule], Rules("a.json", content));

    [Theory]
    [InlineData("nome,valor\nAna,1\nBia,2\n\n\n")]
    [InlineData("\uFEFFnome;valor\r\nAna;1,5\r\nBia;2,7\r\n")]
    [InlineData("nome\tvalor\nAna\t1,5")]
    [InlineData("nome,obs\n\"Silva, Ana\",\"linha 1\nlinha 2\"\nBia,\"disse \"\"oi\"\"\"")]
    [InlineData("Valor, R$;Data\n1,50;hoje")]
    [InlineData("sep=;\nnome;valor\nAna;1")]
    [InlineData("valor\n1,5\n2,7")]
    [InlineData("nome\nAna\nBia")]
    [InlineData("a,b\n,\n1,")]
    [InlineData("nome|valor\nAna|1,5\nBia|2")]
    public void A_table_with_the_same_columns_passes(string content) => Assert.Empty(Rules("a.csv", content));

    [Theory]
    [InlineData("nome,valor\nAna,1\nSilva, Bia,2", GeneralValidator.CsvColumnsRule, "line 3 has 3")]
    [InlineData("nome,obs\nAna,\"a\nb\"\nBia", GeneralValidator.CsvColumnsRule, "line 4 has 1")]
    [InlineData("sep=;\nnome;valor\nAna", GeneralValidator.CsvColumnsRule, "line 3 has 1")]
    [InlineData("Vendas do mes\nproduto,valor\nA,1", GeneralValidator.CsvColumnsRule, "line 2 has 2")]
    [InlineData("\nnome,valor\nAna,1", GeneralValidator.CsvHeaderRule, "blank")]
    [InlineData(",,\n1,2,3", GeneralValidator.CsvHeaderRule, "blank")]
    [InlineData("nome,obs\nAna,\"aberta\nBia,x", GeneralValidator.CsvQuoteRule, "a.csv:2:")]
    public void A_broken_table_names_the_line(string content, string rule, string text)
    {
        var finding = Assert.Single(GeneralValidator.Run([new AuditedText("a.csv", content)], [new OutputSpec("*", "final")], _ => true));

        Assert.Equal(("blocking", rule), (finding.Severity, finding.Rule));
        Assert.Contains(text, finding.Message);
    }

    [Theory]
    [InlineData("a.csv")]
    [InlineData("a.json")]
    public void A_file_in_utf16_is_told_to_be_saved_as_utf8(string path)
    {
        var read = System.Text.Encoding.UTF8.GetString([0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes("[1]\n[2]")]);

        var finding = Assert.Single(GeneralValidator.Run([new AuditedText(path, read)], [new OutputSpec("*", "final")], _ => true));

        Assert.Equal(GeneralValidator.EncodingRule, finding.Rule);
        Assert.Contains("save it as UTF-8", finding.Message);
    }

    [Fact]
    public void The_contract_is_no_delivery_even_where_the_globs_match_it() =>
        Assert.Equal(["notas.md", "out/BRIEF.md"],
            (Kind with { Outputs = [new OutputSpec("**/*.md", ArtifactRoles.Final)] }).Delivered(["brief.md", "notas.md", "out/BRIEF.md"]));

    [Theory]
    [InlineData("**/*.md", "notas.md", "out/BRIEF.md", "out/parts/a.md")]
    [InlineData("parts/**/*.md", "parts/a.md")]
    [InlineData("./Parts/a.md", "parts/a.md")]
    [InlineData("BRIEF.md", "BRIEF.md")]
    public void The_working_files_are_a_delivery_only_where_the_project_names_them(string glob, params string[] delivered)
    {
        var kind = new KindRegistry().Resolve(JobKinds.General, new RepoConfig(null, null, null, Outputs: [new RepoOutput(glob)]));

        Assert.Equal(delivered, kind.Delivered(["BRIEF.md", "parts/a.md", "notas.md", "out/BRIEF.md", "out/parts/a.md"]));
    }

    [Theory]
    [InlineData(new[] { "parts/engine.md", "notas.md" }, new[] { "parts/engine.md", "notas.md" })]
    [InlineData(new[] { "parts/engine.md" }, new[] { "parts/engine.md" })]
    [InlineData(new[] { "brief.md", "parts/engine.md", "notas.md" }, new[] { "notas.md" })]
    public void A_folder_of_parts_is_the_projects_own_unless_the_job_wrote_a_brief(string[] changed, string[] delivered) =>
        Assert.Equal(delivered, (Kind with { Outputs = [new OutputSpec("**/*.md", ArtifactRoles.Final)] }).Delivered(changed, ArtifactRoles.Final));

    [Theory]
    [InlineData("[a](dados.csv) ![b](../img/a%20b.png \"titulo\") [c](/README.md#uso)")]
    [InlineData("[a](https://x.com/y.md) [b](#secao) [c](mailto:a@b.com) [d](//cdn.x/y)")]
    [InlineData("`[a](nada.md)`\n```\n[a](nada.md)\n```\n<!-- [a](nada.md) -->")]
    [InlineData("codigo:\n\n    [a](nada.md)\n\n\t[b](nada.md)\n\n- item\n\n      [c](nada.md)")]
    [InlineData("o valor a[i](x) e m[0][1](y)")]
    [InlineData("[a](<../img/a b.png>) [pasta](../img/) [fim]\n\n[fim]: dados.csv \"x\"\n[^1]: nota")]
    public void A_link_that_leads_somewhere_or_is_not_a_path_passes(string content) =>
        Assert.Empty(Rules("out/a.md", content, "out/dados.csv", "img/a b.png", "img", "README.md"));

    [Theory]
    [InlineData("texto\n\n[a](nada.md)", "out/a.md:3")]
    [InlineData("[ref]\n\n[ref]: nada.md", "out/a.md:3")]
    [InlineData("```\nx\n```\n[a](dados.csv)", "out/a.md:4")]
    [InlineData("[a](../../fora.md)", "out/a.md:1")]
    [InlineData("- item\n\n    [a](nada.md)", "out/a.md:3")]
    [InlineData("texto\n    [a](nada.md)", "out/a.md:2")]
    [InlineData("[![x](https://a.b/c.png)](nada.md)", "out/a.md:1")]
    public void A_link_that_leads_nowhere_blocks(string content, string place)
    {
        var finding = Assert.Single(GeneralValidator.Run([new AuditedText("out/a.md", content)], Kind.Outputs, _ => false));

        Assert.Equal(GeneralValidator.LinkRule, finding.Rule);
        Assert.StartsWith(place, finding.Message);
    }
}
