using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class FactualAuditTests
{
    private static IReadOnlyList<CheckFinding> Audit(string text, string given = "", string path = "main.md", string? unread = null,
        FactualAuditOptions? options = null, string request = "") =>
        FactualAudit.Run([new AuditedText(path, text)], new FactCorpus([given, request], unread) { Request = [request] }, options ?? new FactualAuditOptions());

    [Theory]
    [InlineData("Escreva para contato@padariaaurora.com.br")]
    [InlineData("Escreva para a [equipe](mailto:oi@example.com)")]
    [InlineData("Visite https://padariaaurora.com/cardapio.")]
    [InlineData("Visite www.padariaaurora.com.br")]
    [InlineData("Visite padariaaurora.com.br hoje")]
    [InlineData("Ligue para (11) 91234-5678")]
    [InlineData("Ligue para +55 11 91234-5678")]
    [InlineData("WhatsApp: 11912345678")]
    [InlineData("[fale](https://wa.me/5511912345678)")]
    [InlineData("Ligue 0800 123 4567")]
    [InlineData("Fale: 11 91234 5678")]
    [InlineData("Fale: (11) 91234–5678")]
    [InlineData("Telefone: 3456-7890")]
    [InlineData("SAC 4004-1234")]
    [InlineData("Central de atendimento 4002-8922")]
    [InlineData("Fale conosco: 3456-7890")]
    [InlineData("**Reservas:** 3456-7890")]
    [InlineData("Reservas: 3456-7890")]
    [InlineData("Contato pelo 3456-7890")]
    [InlineData("Contato: 3456-7890 ou no balcão")]
    [InlineData("Reservas: 3456-7890 ou no balcão")]
    [InlineData("Central de atendimento: 4002-8922 de segunda a sexta")]
    [InlineData("| Nome | Contato |\n|---|---|\n| Ana | 3456-3890 |")]
    [InlineData("Ana. Tel. 3456-7890")]
    [InlineData("| Nome | Telefone |\n| --- | --- |\n| Ana | 98765-4321 |")]
    [InlineData("[fale](https://api.whatsapp.com/send?text=Oi%20tudo&phone=5511912345678)")]
    [InlineData("---\nmarp: true\nfooter: |\n  Fale\n  oi@padaria.com\nstyle: |\n  a { width: 40% }\n---\n# Oi")]
    [InlineData("# Oi\n\n<!-- _header: x -->\n<!-- footer: oi@padaria.com -->")]
    [InlineData("---\nmarp: true\nfooter: oi@padaria.com\n---\n# Padaria")]
    public void An_invented_contact_blocks(string text)
    {
        var finding = Assert.Single(Audit(text, "Faça um folheto da Padaria Aurora"));

        Assert.Equal(("blocking", "ungrounded_entity", "main.md"), (finding.Severity, finding.Rule, finding.File));
        Assert.StartsWith($"main.md:{text.Split('\n').ToList().FindIndex(l => l.Contains("padaria", StringComparison.OrdinalIgnoreCase) || l.Any(char.IsDigit) || l.Contains('@')) + 1}: ", finding.Message);
    }

    [Theory]
    [InlineData("Escreva para Contato@Aurora.com", "o e-mail é contato@aurora.com.")]
    [InlineData("https://www.aurora.com/menu/", "site: http://aurora.com/menu")]
    [InlineData("aurora.com", "veja https://aurora.com/menu")]
    [InlineData("https://wa.me/5511912345678?text=Oi%20tudo%2010", "use https://wa.me/5511912345678?text=Oi%20tudo%2010")]
    [InlineData("https://api.whatsapp.com/send?phone=%2B5511912345678&text=Oi%2010", "whatsapp 11 91234-5678")]
    [InlineData("https://wa.me/message/ABC123456789", "https://wa.me/message/ABC123456789")]
    [InlineData("(11) 91234-5678 e (21) 98765-4321", "fones 11 91234 5678 21 98765 4321")]
    [InlineData("Ligue 3456-7890 ou 4567-8901", "3456-7890 4567-8901")]
    [InlineData("Contato: consumo de 1500-2500 kcal", "de 1500 a 2500 kcal")]
    [InlineData("veja https://aurora.com e 45%", "Ana,https://aurora.com,45%")]
    [InlineData("(11) 91234-5678", "fone 11912345678")]
    [InlineData("+55 11 91234-5678", "fone (11) 91234.5678")]
    [InlineData("https://wa.me/5511912345678", "whatsapp (11) 91234-5678")]
    [InlineData("Total de R$ 1.234,56", "total: 1,234.56")]
    [InlineData("Total de R$ 2,5 milhões", "2.500.000 de receita")]
    [InlineData("Subiu 45%", "0,45 de alta")]
    [InlineData("Custou US$ 0.4106", "custo: US$ 0,4106")]
    [InlineData("Foram 15.000 alunos", "alunos;ano\n15000;2024")]
    [InlineData("Foram 15.000 alunos", "2024,15000,3")]
    [InlineData("Dia 12 de março de 2026", "prazo 12/03/2026")]
    [InlineData("On March 12, 2026", "prazo 2026-03-12")]
    [InlineData("Dia 12 de março", "prazo 2026-03-12")]
    [InlineData("Dia 12/03/2026", "prazo 12/3")]
    [InlineData("Aberto às 14h30", "abre 14:30")]
    [InlineData("Aberto das 8h às 18h", "funciona das 8 às 18h")]
    [InlineData("Open at 5 pm", "das 9 às 17h")]
    public void The_same_value_written_otherwise_is_known(string text, string given) => Assert.Empty(Audit(text, given));

    [Theory]
    [InlineData("https://aurora.com/loja", "https://aurora.com")]
    [InlineData("aurora.com", "contato@aurora.com")]
    [InlineData("(21) 3456-7890", "3456-7890")]
    [InlineData("(55) 3456-7890", "(11) 3456-7890")]
    [InlineData("Contatos: 3456-7890 e 3456-9999", "3456-9999")]
    [InlineData("https://wa.me/5511912345678", "https://wa.me/5511900000000?text=5511912345")]
    public void A_contact_made_from_a_given_one_still_blocks(string text, string given) =>
        Assert.Equal("blocking", Assert.Single(Audit(text, given)).Severity);

    [Theory]
    [InlineData("Crescemos 37% no ano")]
    [InlineData("Custa R$ 49,90")]
    [InlineData("Faturou 3 milhões")]
    [InlineData("Atende 12.500 clientes")]
    public void An_unknown_figure_is_only_a_note_that_no_repair_reads(string text)
    {
        var findings = Audit(text, "Faça um folheto");

        Assert.Equal("note", Assert.Single(findings).Severity);
        Assert.Empty(CheckFindings.ForRepair(findings, []));
    }

    [Theory]
    [InlineData("Dia 12 de março de 2026")]
    [InlineData("Dia 12/03/2026")]
    [InlineData("Aberto às 14h30")]
    [InlineData("Emergência 3456-7890")]
    [InlineData("ISSN 1234-5678")]
    [InlineData("Reservas de 1500-2500 toneladas")]
    [InlineData("Reserva financeira de 5000-8000 reais")]
    [InlineData("A central atende 1000-5000 pessoas por dia")]
    [InlineData("Central hidrelétrica: 2500-3500 MW")]
    [InlineData("Reservas: 1500-2500 toneladas")]
    [InlineData("Reservas: 1500-2500 ou mais")]
    [InlineData("Reservas: 1500-2500 de soja")]
    [InlineData("O contato com 1500-2500 clientes")]
    [InlineData("Atendimento: 2500-4000 casos")]
    [InlineData("Atendimento: 2500-4000 para clientes novos")]
    [InlineData("Atendimento: 2500-4000 com desconto")]
    [InlineData("Atendimento: 3456-7890 todos os dias")]
    [InlineData("Atendimento: 2500-4000 de janeiro a março")]
    [InlineData("Contato: 4004-4321 Ana")]
    [InlineData("Atendimento ao cliente: 4002-4321")]
    [InlineData("A central de atendimento da nossa loja mais antiga funciona no 4002-4321")]
    [InlineData("4002-4321 é o número novo da nossa central")]
    [InlineData("| Nome | Contatos |\n|---|---|\n| Ana | 3456-3890 |")]
    [InlineData("| Canal | Custo por contato |\n|---|---|\n| Loja | 1500-2500 |")]
    [InlineData("| Canal | Contato com clientes |\n|---|---|\n| Loja | 1500-2500 |")]
    [InlineData("Banco Central, processo 4521-8890")]
    [InlineData("| Local | Atendimento |\n|---|---|\n| Loja | 2500-4000 |")]
    [InlineData("De 1500-2500 kcal")]
    [InlineData("Contato: seg a sex. Pedido 1234-5678")]
    [InlineData("| Telefone | Pedido |\n|---|---|\n| não tem | 98765-4321 |")]
    [InlineData("Depois, [Inserir Gráfico]")]
    [InlineData("Depois, [Insert Image]")]
    public void An_unknown_date_or_figure_only_warns(string text) =>
        Assert.Equal("warning", Assert.Single(Audit(text, "Faça um folheto")).Severity);

    [Theory]
    [InlineData("## 2.1 Escopo\n1. Um\n2. Dois\n\nVersão 1.2.3 de 2026, 12pt, 1920x1080, seção 3.4, 100% artesanal")]
    [InlineData("De 2019-2020 até 2023-2024, CEP 01310-100, CNPJ 12.345.678/0001-90")]
    [InlineData("[ir](#contato) [parte](partes/a.md) ![w:40% bg right:60%](img/a.png) http://localhost:3000/x")]
    [InlineData("---\nmarp: true\nsize: 16:9\nurl: https://x.com\n---\n<!-- _class: a 40% -->\n<style>a{width:80%;src:url(https://fonts.com/a)}</style>")]
    [InlineData("<div style=\"width: 45%\">Oi</div>\n\n```css\na { width: 45%; background: url(https://x.com/a.png) }\n```")]
    [InlineData("Machado (1822-1889, 1822–1889), páginas 1234-1450. Contato: seg a sex. Período 1822-1889")]
    [InlineData("O pacote java.com.sun.Test e o app.com.exemplo")]
    [InlineData("Feito com ASP.NET, socket.io e Node.js; pacote @marp-team/marp-cli@4.5.1, git@github.com:a/b.git")]
    public void What_only_looks_like_a_fact_is_left_alone(string text) => Assert.Empty(Audit(text));

    [Theory]
    [InlineData("a.csv", "nome,site,alta\nAna,https://aurora.com,45%\n\"Bia, a \"\"boa\"\"\",(11) 91234-5678,15000")]
    [InlineData("a.csv", "nome;site;alta\nAna;https://aurora.com;45%\nBia;(11) 91234-5678;15000")]
    [InlineData("a.json", "[\"https://aurora.com\",45,\"45%\",\"(11) 91234-5678, \\\"oi\\\"\",15000,15000]")]
    public void Each_cell_is_read_on_its_own(string path, string text)
    {
        Assert.Empty(Audit(text, "https://aurora.com 45% (11) 91234-5678 15000", path));

        var unknown = Audit(text, path: path);
        Assert.Equal(2, unknown.Count(f => f.Severity == "blocking"));
        Assert.Contains(unknown, f => f.Message.Contains("\"https://aurora.com\""));
        Assert.Contains(unknown, f => f.Severity == "note" && f.Message.Contains("\"15000"));
    }

    [Theory]
    [InlineData("a.csv", "nome,telefone,pedido\nAna,98765-4321,1234-5678")]
    [InlineData("a.tsv", "nome\ttelefone_1\tpedido\nAna\t98765-4321\t1234-5678")]
    [InlineData("a.json", "{\"phoneNumbers\": [\n\"98765-4321\"],\n\"pedido\": \"1234-5678\"}")]
    [InlineData("a.json", "{\"contato_comercial\": \"98765-4321\",\n\"contatos\": \"3456-3890\"}")]
    [InlineData("a.csv", "nome,contato,reservas\nAna,98765-4321,3456-3890")]
    [InlineData("a.csv", "nome,Contato Comercial,contato_com_clientes\nAna,98765-4321,3456-3890")]
    public void The_name_of_a_value_says_whether_it_is_a_phone(string path, string text) =>
        Assert.Equal([("blocking", true), ("warning", false)],
            Audit(text, path: path).Select(f => (f.Severity, f.Message.Contains("98765-4321"))));

    [Fact]
    public void Two_ranges_of_the_same_measure_only_warn() =>
        Assert.All(Audit("Reservas: 1500-2500 e 3000-4000 toneladas"), f => Assert.Equal("warning", f.Severity));

    [Fact]
    public void Typst_code_is_not_read_and_its_content_is()
    {
        const string Source = """
            #import "@preview/cetz:0.3.1": canvas
            #set page(margin: (x: 12%, y: 10%)) // TODO: 45%
            #show heading: it => [ #text(fill: rgb("#123456"))[#it.body] ]
            #grid(columns: (30%, 70%), [Alta de 37%], image("a.png", width: 80%))
            Fale com #link("mailto:oi@aurora.com")[a equipe] ou joao\@aurora.com e https://aurora.com/a
            """;

        var findings = Audit(Source, path: "main.typ");

        Assert.Equal(3, findings.Count(f => f.Severity == "blocking"));
        Assert.All(findings.Where(f => f.Severity == "blocking"), f => Assert.StartsWith("main.typ:5: ", f.Message));
        Assert.Contains("\"37%\"", Assert.Single(findings, f => f.Severity == "note").Message);
    }

    [Theory]
    [InlineData("TODO: escrever a conclusão")]
    [InlineData("## TODO")]
    [InlineData("| preço | TODO |")]
    [InlineData("TODO preencher")]
    [InlineData("Valor: TBD")]
    [InlineData("Lorem ipsum dolor")]
    [InlineData("Fale com [inserir telefone]")]
    [InlineData("Call [Insert name here]")]
    public void A_draft_marker_blocks(string text)
    {
        var finding = Assert.Single(Audit(text));
        Assert.Equal(("blocking", "draft_marker"), (finding.Severity, finding.Rule));
    }

    [Theory]
    [InlineData("todo o time trabalhou; Todo dia; o dia todo", "")]
    [InlineData("TODO O TIME VENCEU", "")]
    [InlineData("# ABERTO O DIA TODO", "")]
    [InlineData("TODO mundo ganha. MÉTODO: ágil", "")]
    [InlineData("| TODO | DOING | DONE |", "")]
    [InlineData("## TODO: comprar pão", "a seção se chama \"TODO: comprar pão\"")]
    [InlineData("[inserir](https://aurora.com)", "https://aurora.com")]
    [InlineData("Clique em [Inserir]. TBC é tuberculose.", "")]
    public void A_word_or_a_given_text_is_no_draft_marker(string text, string given) => Assert.Empty(Audit(text, given));

    [Theory]
    [InlineData("O estado TBD vem antes", "Documente o fluxo TBD do time", true)]
    [InlineData("O estado TBD vem antes", "O estado TBD vem antes", true)]
    [InlineData("O estado TBD vem antes", "Explique o que está no TBD do time", true)]
    [InlineData("O estado TBD vem antes", "Documente o fluxo TBD e não deixe TBD em outra parte", true)]
    [InlineData("Nome: [inserir nome]", "Um modelo de contrato com campos [inserir ...]", true)]
    [InlineData("Lorem ipsum dolor", "Substitua o lorem ipsum", true)]
    [InlineData("O estado TBD vem antes", "Entregue sem TODO, TBD ou lorem ipsum", false)]
    [InlineData("O estado TBD vem antes", "Finish it, no TBD left", false)]
    [InlineData("O estado TBD vem antes", "Escreva o relatório e não deixe nenhum TBD", false)]
    [InlineData("Lorem ipsum dolor", "Documente o fluxo TBD do time", false)]
    [InlineData("TODO: concluir", "TODO O TIME participa", false)]
    public void A_marker_the_request_mentions_only_warns_unless_it_is_refused(string text, string request, bool mentioned) =>
        Assert.Equal(mentioned ? "warning" : "blocking", Assert.Single(Audit(text, request: request)).Severity);

    [Fact]
    public void A_marker_only_the_repository_mentions_still_blocks() =>
        Assert.Equal("blocking", Assert.Single(Audit("O estado TBD vem antes", given: "Documente o fluxo TBD do time")).Severity);

    /// <summary>Read over and over it takes minutes, and the time limit of the patterns ends the audit with an error.</summary>
    [Theory]
    [InlineData("[inserir ", 0)]
    [InlineData("[inserir x] ", 1)]
    public void Many_open_fields_in_a_line_are_read_once(string field, int findings) =>
        Assert.Equal(findings, Audit(string.Concat(Enumerable.Repeat(field, 50_000)), given: "[inserir y]").Count);

    [Fact]
    public void Sources_that_were_not_read_and_the_options_decide_what_blocks()
    {
        const string Text = "oi@aurora.com, 37% e TBD";

        var partial = Audit(Text, unread: "the attachment menu.pdf");
        var relaxed = Audit(Text, options: new() { Contacts = "off", DatesAndNumbers = "blocking" });

        Assert.Equal("draft_marker", Assert.Single(partial, f => f.Severity == "blocking").Rule);
        Assert.Contains(partial, f => f.Message.Contains("menu.pdf"));
        Assert.DoesNotContain(relaxed, f => f.Message.Contains("oi@aurora.com"));
        Assert.Contains(relaxed, f => f.Severity == "blocking" && f.Message.Contains("37%"));
    }

    [Theory]
    [InlineData("2026-09-05", "alta;05-09-26")]
    [InlineData("5 de setembro de 2026", "05.09.26")]
    [InlineData("9 de maio de 2026", "05-09-26")]
    [InlineData("September 5, 2026", "2026/09/05")]
    [InlineData("05/09/2026", "Sep 5, 2026")]
    public void A_date_in_another_format_or_language_is_the_same(string text, string given) => Assert.Empty(Audit(text, given));

    private const string Calls = """
        id;regiao;tipo;horas;reaberto
        1;Norte;sem sinal;10,5;nao
        2;Norte;lentidão;2,5;sim
        3;Serra;Sem Sinal;40,0;nao
        4;Serra;fatura;1.007,0;nao
        5;Sul;fatura;3,3;nao
        6;Sul;lentidao;4,0;sim
        7;Sul;lentidao;5,0;nao
        """;

    [Theory]
    [InlineData("Foram 1.072,3 horas no total")]
    [InlineData("O tempo médio foi de 153,19 reais")]
    [InlineData("| Serra | 98% | 1.047,00 |")]
    [InlineData("A Serra tem 29% dos chamados")]
    [InlineData("Fatura é rápida. Sem sinal e lentidão somam 71% dos chamados")]
    [InlineData("Aprovado por 58 dos 71 moradores (81,7%)")]
    public void A_figure_that_a_simple_sum_over_the_sources_gives_is_known(string text) =>
        Assert.Empty(Audit(text, $"58 a favor, de 71\n{Calls}"));

    private const string Sales = """
        venda;loja;total;situacao
        1;Norte;1000,50;ok
        2;Sul;2000,25;cancelada
        3;Sul;3000,10;ok
        4;Norte;4000,40;ok
        """;

    [Theory]
    [InlineData("Faturamento sem canceladas: R$ 10.001,25", false)]
    [InlineData("Faturamento total: R$ 10.001,25", false)]
    [InlineData("Norte vendeu R$ 5.000,35 e Sul R$ 5.000,90", false)]
    [InlineData("Norte vendeu R$ 5.000,90 e Sul R$ 5.000,35", true)]
    [InlineData("Em 2026 foram R$ 5.000,90 no Norte e R$ 5.000,35 no Sul", true)]
    [InlineData("Em 2026 foram R$ 5.000,35 no Norte e R$ 5.000,90 no Sul", false)]
    public void A_sum_of_the_wrong_rows_or_of_the_other_group_is_not_confirmed(string text, bool confirmed) =>
        Assert.Equal(confirmed, !Audit(text, $"2026\n{Sales}").Any(f => f.Message.StartsWith("Calculated", StringComparison.Ordinal)));

    [Fact]
    public void The_audit_stops_when_the_job_is_cancelled()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            FactualAudit.Run([new AuditedText("a.md", "R$ 7,13")], new FactCorpus([Sales]), new FactualAuditOptions(), stop.Token));
    }

    [Fact]
    public void The_other_figures_come_in_one_note_with_their_places()
    {
        const string Text = "Total de 1.072,9 horas\n\nO Norte tem 98% das horas\n\n5 x 88,04 dá R$ 440,20\n\nDia 12/03/2026";

        var findings = Audit(Text, $"5;88,04\n{Calls}");

        Assert.Equal(2, findings.Count);
        Assert.Equal(["note", "warning"], findings.Select(f => f.Severity));
        Assert.StartsWith("Calculated or not found in the sources, check: main.md:1 \"1.072,9\", 3 \"98%\", 5 \"R$ 440,20\".", findings[0].Message);
    }

    [Fact]
    public void A_repeated_fact_is_one_finding_and_a_long_list_is_cut()
    {
        var repeated = Assert.Single(Audit("oi@a.com\n\noi@a.com"));
        var many = Audit(string.Join('\n', Enumerable.Range(0, 100).Select(i => $"x{i}@a.com e {i + 1},5%")));

        Assert.StartsWith("main.md:1 (also 3): ", repeated.Message);
        // The prompt of a repair keeps 60 lines.
        Assert.InRange(many.Count, 2, 59);
        Assert.Equal("blocking", many[0].Severity);
    }

    [Theory]
    [InlineData("main.md", true)]
    [InlineData("out/resumo.csv", true)]
    [InlineData("theme.css", false)]
    [InlineData("theme.typ", false)]
    [InlineData("DESIGN.md", false)]
    [InlineData("README.md", false)]
    [InlineData(".capataz.json", false)]
    public void Only_what_the_delivery_says_is_audited(string path, bool audited) =>
        Assert.Equal(audited, FactualAudit.Audits(path, ["DESIGN.md", "theme.typ", "theme.css"]));

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_stage_runner_reads_the_texts_of_a_commit_and_what_changed_after_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-facts");
        var runner = Build.StageRunner(new Capataz.Core.Git.WorktreeManager(repo.Git, Build.Reaper()), new DataPaths(data.Path));
        async Task<string> CommitAsync()
        {
            await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
            await repo.Git.RunCheckedAsync(repo.Path, ["-c", "user.name=T", "-c", "user.email=t@localhost", "commit", "-q", "-m", "c"]);
            return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        }
        File.WriteAllText(Path.Combine(repo.Path, "ação [1].md"), "fale: oi@aurora.com\n");
        File.WriteAllBytes(Path.Combine(repo.Path, "dados"), [0, 1, 2, 0]);
        File.WriteAllText(Path.Combine(repo.Path, "grande.csv"), new string('1', 600_000));
        File.WriteAllText(Path.Combine(repo.Path, "contrato.PDF"), "x");
        File.WriteAllText(Path.Combine(repo.Path, "logo.png"), "x");
        var first = await CommitAsync();
        File.WriteAllText(Path.Combine(repo.Path, "café.md"), "novo\n");
        File.Delete(Path.Combine(repo.Path, "grande.csv"));
        var second = await CommitAsync();

        var texts = await runner.ReadTextsAsync(repo.Path, first, default);

        Assert.Contains("fale: oi@aurora.com\n", texts.Text);
        Assert.Contains("# Test repo", texts.Text);
        Assert.Equal((1, 1), (texts.LeftOut, texts.Documents));
        Assert.Equal(["café.md"], await runner.ChangedFilesAsync(repo.Path, first, second, default));
    }
}
