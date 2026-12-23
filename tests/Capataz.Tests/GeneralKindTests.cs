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
        Assert.Equal([".capataz-work/BRIEF.md"], Kind.ContractOf(3)!);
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

    private static FilePlacement Place(string request, string path, params string[] outputs) =>
        StrayFiles.Of([path, .. outputs], ["docs/guia.md", "contratos/acme/contrato.md", "notas/b.md"], Kind, request, "/repo");

    [Theory]
    [InlineData("Resuma as notas", "resumo.md")]
    [InlineData("Escreva um relatorio a partir de notas/b.md, com os mesmos numeros do comeco ao fim", "relatorio-outubro.md")]
    [InlineData("Escreva out/plano.md", "rascunhos/versao-1.md")]
    public void With_nothing_in_the_outputs_a_file_the_request_says_nothing_of_is_moved(string request, string path)
    {
        var placement = Place(request, path);

        var finding = Assert.Single(placement.Findings);
        Assert.Equal(("blocking", "output_misplaced", path), (finding.Severity, finding.Rule, finding.File));
        Assert.Contains($"in out/{path}, unless", finding.Message);
        Assert.Empty(placement.Asked);
        // Once the outputs have something, what is left is only pointed out.
        placement = Place(request, path, "out/a.md");
        Assert.Equal(("warning", false), (Assert.Single(placement.Findings).Severity, placement.Verified));
    }

    [Theory]
    [InlineData("Quero os resumos em docs/resumos", "docs/resumos/a.md", true)]
    [InlineData("O destino é docs/resumos", "docs/resumos/a.md", true)]
    [InlineData("Destino: relatórios", "relatorios/a.md", true)]
    [InlineData("Results go to reports", "reports/a.md", true)]
    [InlineData("Um arquivo por dia: diario/AAAA-MM-DD.md", "diario/2026-01-02.md", true)]
    [InlineData("Renomeie os arquivos de notas com a data na frente", "notas/2026-01-02-b.md", true)]
    [InlineData("Traduza docs/guia.md e grave em docs/en", "docs/en/guia.md", true)]
    [InlineData("Crie um README", "README.md", true)]
    [InlineData("Escreva guia.md", "guia.md", true)]
    [InlineData("Escreva C:\\repo\\guia.md", "guia.md", true)]
    [InlineData("Grave na pasta do projeto", "resumo.md", false)]
    [InlineData("Grave em .", "resumo.md", false)]
    [InlineData("Grave em /repo", "resumo.md", false)]
    [InlineData("Escreva um guia na raiz", "manual.md", false)]
    [InlineData("Renomeie tudo com a data na frente", "2026-01-02.md", false)]
    [InlineData("Escreva um resumo por cliente ao lado de cada contrato", "contratos/acme/resumo.md", false)]
    [InlineData("Escreva o plano", "plano.md", false)]
    [InlineData("Nao grave nada em notas", "notas/resumo.md", false)]
    [InlineData("A pasta notas nao muda", "notas/resumo.md", false)]
    public void A_file_the_request_may_have_asked_for_there_is_never_moved(string request, string path, bool verified)
    {
        var placement = Place(request, path);

        Assert.Equal([path], placement.Asked);
        Assert.Equal(verified, placement.Verified);
        Assert.All(placement.Findings, f => Assert.Equal("warning", f.Severity));
        // Only the whole name of the file leaves nothing to say.
        Assert.Equal(!request.Contains("guia.md") || path != "guia.md", placement.Findings.Count > 0);
        // With the delivery in its place too, the file stays, named and not verified.
        placement = Place(request, path, "out/a.md");
        Assert.Equal((path, "warning", false), (Assert.Single(placement.Findings).File, placement.Findings[0].Severity, placement.Verified));
    }

    [Fact]
    public void A_file_of_the_user_is_never_moved_and_the_files_of_the_plan_are_not_pointed_out()
    {
        Assert.Equal("warning", Assert.Single(StrayFiles.Of(["do-usuario.md"], ["do-usuario.md"], Kind, "Resuma as notas", "/repo").Findings).Severity);
        Assert.Equal(["docs/guia.md"], StrayFiles.Delivered(["docs/guia.md"], ["docs/guia.md"], Kind, "Atualize docs/guia.md", "/repo"));

        var placement = StrayFiles.Of(["out/a.md", "gerar.py", ".capataz-work/BRIEF.md", ".capataz-work/parts/a.md", ".x/c.md"], [], Kind, "Resuma as notas", "/repo");

        Assert.Equal(("warning", "gerar.py", false), (Assert.Single(placement.Findings).Severity, placement.Findings[0].File, placement.Verified));
    }

    [Fact]
    public void Files_moved_to_the_outputs_keep_their_folders_and_never_share_a_place()
    {
        string[] Destinations(KindDefinition kind, IReadOnlyList<string> users, params string[] files) =>
            [.. StrayFiles.Of(files, users, kind, "Resuma tudo", "/repo").Findings.Select(f =>
                System.Text.RegularExpressions.Regex.Match(f.Message, @"complete content in (.+?), unless").Groups[1].Value)];

        Assert.Equal(["out/financeiro/a.md", "out/saude/a.md"], Destinations(Kind, [], "financeiro/a.md", "saude/a.md"));
        // The user already has a file there.
        Assert.Equal(["out/x-a.md"], Destinations(Kind, ["out/x/a.md"], "x/a.md"));
        var flat = Kind with { Outputs = [new("saida/*.md", ArtifactRoles.Final)] };
        Assert.Equal(["saida/financeiro-a.md", "saida/saude-a.md"], Destinations(flat, [], "financeiro/a.md", "saude/a.md"));
        var one = Destinations(Kind with { Outputs = [new("saida/tudo.md", ArtifactRoles.Final)] }, [], "a.md", "b.md");
        Assert.Equal("saida/tudo.md", one[0]);
        Assert.StartsWith("a new file of its own", one[1]);
    }

    [Theory]
    [InlineData("Organize as notas em subpastas por tema")]
    [InlineData("Separe por tema em uma pasta nova")]
    [InlineData("Escreva um arquivo para cada tema")]
    [InlineData("Sort it into subfolders")]
    [InlineData("Write one file per topic")]
    public void A_request_for_folders_or_many_files_moves_nothing(string request)
    {
        var placement = StrayFiles.Of(["financeiro/a.md", "saude/a.md"], [], Kind, request, "/repo");

        Assert.Equal(["financeiro/a.md", "saude/a.md"], placement.Asked);
        Assert.All(placement.Findings, f => Assert.Equal("warning", f.Severity));
        Assert.False(placement.Verified);
    }

    [Theory]
    [InlineData("Escreva o plano", "notas.md", false)]
    [InlineData("Escreva o plano", ".github/ci.yml", false)]
    [InlineData("Escreva o plano e atualize notas.md", "notas.md", true)]
    public void A_file_of_the_user_that_is_changed_or_deleted_with_no_mention_is_not_verified(string request, string path, bool verified)
    {
        var changed = StrayFiles.Of(["out/plano.md", path], [path], Kind, request, "/repo");
        Assert.Equal(verified, changed.Verified);
        Assert.Equal(verified ? [] : [path], changed.Findings.Select(f => f.File));

        // A deletion is always said.
        var deleted = StrayFiles.Of(["out/plano.md"], [path], Kind, request, "/repo", [path]);
        Assert.Equal(verified, deleted.Verified);
        Assert.Equal(("warning", path), (Assert.Single(deleted.Findings).Severity, deleted.Findings[0].File));
        Assert.Contains("deleted", deleted.Findings[0].Message);
    }

    [Theory]
    [InlineData("saida/planilha.xlsx")]
    [InlineData("script.py")]
    public void A_file_of_another_type_nobody_reviewed_is_not_verified(string path)
    {
        var placement = StrayFiles.Of(["out/a.md", path], [], Kind, "Resuma e gere " + path, "/repo");

        Assert.False(placement.Verified);
        Assert.Equal(path, Assert.Single(placement.Findings).File);
    }

    [Fact]
    public void A_long_request_with_many_files_is_read_in_time()
    {
        var request = string.Concat(Enumerable.Repeat("nao grave a pasta do relatorio em nada disso ", 4_500));
        string[] files = [.. Enumerable.Range(0, 300).Select(i => $"pasta/sub{i}/relatorio-{i}.md")];
        var clock = System.Diagnostics.Stopwatch.StartNew();

        StrayFiles.Of(files, [], Kind, request, "/repo");

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
    }

    [Fact]
    public void What_the_setup_left_where_the_delivery_goes_is_named()
    {
        string[] generated = ["out/modelo.md", "cache.txt", "docs/base.csv", "out/feito.md"];

        var finding = Assert.Single(StrayFiles.LeftOut(generated, ["out/feito.md"], Kind, "Atualize docs", "/repo"));

        Assert.Equal("warning", finding.Severity);
        Assert.EndsWith("counts: out/modelo.md, docs/base.csv.", finding.Message);
    }

    [Fact]
    public void The_workers_are_told_first_where_the_files_go_also_when_the_project_says_it()
    {
        var own = new KindRegistry().Resolve(JobKinds.General, new RepoConfig(null, null, null, Outputs: [new RepoOutput("saida/*.md")]));

        Assert.Contains("out/", Kind.WorkerRules!.Split('\n')[0]);
        Assert.Contains("saida/*.md", own.WorkerRules!.Split('\n')[0]);
        Assert.DoesNotContain("out/", own.WorkerRules);
    }

    [Fact]
    public void Gaps_and_contradictions_of_the_sources_are_in_the_rules_and_in_the_rubric()
    {
        Assert.Contains(DeclaredGaps.WriterRule, Kind.WorkerRules);
        Assert.Contains(DeclaredGaps.ContradictionRule, Kind.WorkerRules);
        Assert.Contains(DeclaredGaps.ReviewChannelRule, Kind.TextRubric);
        Assert.Contains(DeclaredGaps.ReviewContradictionRule, Kind.TextRubric);
    }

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
        Assert.Equal(["BRIEF.md", "notas.md", "out/BRIEF.md"],
            (Kind with { Outputs = [new OutputSpec("**/*.md", ArtifactRoles.Final)] }).Delivered([".capataz-work/brief.md", "BRIEF.md", "notas.md", "out/BRIEF.md"]));

    [Theory]
    [InlineData("**/*.md", "notas.md", "out/BRIEF.md", "out/parts/a.md")]
    [InlineData(".capataz-work/parts/**/*.md", ".capataz-work/parts/a.md")]
    [InlineData("./.capataz-work/Parts/a.md", ".capataz-work/parts/a.md")]
    [InlineData(".capataz-work/BRIEF.md", ".capataz-work/BRIEF.md")]
    public void The_working_files_are_a_delivery_only_where_the_project_names_them(string glob, params string[] delivered)
    {
        var kind = new KindRegistry().Resolve(JobKinds.General, new RepoConfig(null, null, null, Outputs: [new RepoOutput(glob)]));

        Assert.Equal(delivered, kind.Delivered([".capataz-work/BRIEF.md", ".capataz-work/parts/a.md", "notas.md", "out/BRIEF.md", "out/parts/a.md"]));
    }

    [Theory]
    [InlineData(new[] { "parts/engine.md", "notas.md" }, new[] { "parts/engine.md", "notas.md" })]
    [InlineData(new[] { "parts/engine.md" }, new[] { "parts/engine.md" })]
    [InlineData(new[] { ".capataz-work/brief.md", "parts/engine.md", "notas.md" }, new[] { "parts/engine.md", "notas.md" })]
    [InlineData(new[] { ".capataz-work/brief.md", ".capataz-work/parts/engine.md", "notas.md" }, new[] { "notas.md" })]
    [InlineData(new[] { ".capataz-work/parts/engine.md" }, new string[0])]
    public void A_folder_of_parts_is_the_projects_own_and_the_work_folder_is_never_a_delivery(string[] changed, string[] delivered) =>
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
