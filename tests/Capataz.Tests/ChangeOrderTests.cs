using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class ChangeOrderTests
{
    // The request of the first real document job, which the router took for a question.
    internal const string Announcement = """
        Escreva um comunicado de uma a duas páginas (A4) da Biblioteca Municipal de Vila Serena, em português, sobre a reforma da sala de leitura.
        Conteúdo: a sala de leitura fecha de 12/01/2027 a 26/02/2027 para troca do piso e da iluminação; o empréstimo de livros continua no balcão do térreo.
        Tom claro e cordial, título em destaque, sem imagens.
        """;

    [Theory]
    [InlineData("O comunicado tem sumário?", true)]
    [InlineData("E quantas páginas tem?", true)]
    [InlineData("Em que página está a tabela?", true)]
    [InlineData("Is there a cover page?", true)]
    [InlineData("Quantas páginas tem? E quantas figuras?", true)]
    [InlineData("Que cores o theme.typ define?", true)]
    [InlineData("Explique a estrutura do documento, sem alterar nenhum arquivo", true)]
    [InlineData("Que fontes o tema usa? Não altere nada.", true)]
    [InlineData("Explain the theme without changing any files", true)]
    [InlineData("Pode escrever um comunicado?", false)]
    [InlineData("Por favor, você poderia incluir uma capa?", false)]
    [InlineData("Consegue trocar a cor? Fica melhor?", false)]
    [InlineData("Can you add a cover page?", false)]
    [InlineData("Will you add a cover page?", false)]
    [InlineData("Por que a capa ficou azul? Troque para verde.", false)]
    [InlineData("Escreva a página\nFicou claro?", false)]
    [InlineData("Como combinado, escreva o comunicado", false)]
    [InlineData("Escreva o comunicado sem alterar o tema", false)]
    [InlineData("Escreva o relatório. Não altere os arquivos do tema.", false)]
    [InlineData("Write the report. Do not change the files in data/", false)]
    [InlineData("Sem alterar nenhum arquivo de parts/, escreva o relatório", false)]
    [InlineData("Escreva o relatório e não altere o arquivo theme.typ", false)]
    [InlineData("Revise e corrija o texto, sem alterar os arquivos do tema", false)]
    [InlineData("Não altere os arquivos do tema.", false)]
    [InlineData("Que fontes o tema usa? Não altere os arquivos do tema.", true)]
    [InlineData("Explique a estrutura, sem alterar os arquivos do projeto", true)]
    [InlineData("Me diga quais fontes o tema usa. Não altere nada no repositório.", true)]
    [InlineData("Quero entender a estrutura do documento, sem alterar nada no projeto", true)]
    [InlineData("Faça uma análise do documento, sem alterar os arquivos do projeto", true)]
    [InlineData("Tell me which fonts the theme uses. Do not change anything in the repository.", true)]
    [InlineData("Quero entender o tema, sem alterar nada na pasta do projeto", true)]
    [InlineData("Quero entender o tema, sem alterar nada no documento inteiro", true)]
    [InlineData("Quero entender o tema. Não altere nada.", true)]
    [InlineData("Escreva o relatório. Não altere nada na pasta dados/", false)]
    [InlineData("Write the report. Do not change anything in the folder data/", false)]
    [InlineData("Escreva o relatório. Não altere o arquivo original.", false)]
    [InlineData("Dá para trocar a cor da capa?", false)]
    [InlineData("Tem como incluir um sumário?", false)]
    [InlineData("Que tal uma capa azul?", false)]
    [InlineData(Announcement, false)]
    [InlineData("", false)]
    public void Only_questions_and_requests_to_change_nothing_may_be_answered_in_text(string prompt, bool expected) =>
        Assert.Equal(expected, ChangeOrder.MayBeQuestion(prompt));

    [Theory]
    [InlineData("crie o arquivo VELOCIDADE-TESTE.md na raiz do repo com o conteudo: teste")]
    [InlineData("Crie um resumo do projeto no arquivo docs/resumo.md")]
    [InlineData("Corrija o typo Helo para Hello no README.md")]
    [InlineData("Por favor, adicione um botão de sair na tela inicial")]
    [InlineData("- Remova o método Foo")]
    [InlineData("Fix the bug in Slug.cs")]
    [InlineData("Please rename Foo to Bar")]
    [InlineData("Implemente o login. Não altere a tela de cadastro.")]
    public void A_prompt_that_opens_with_an_order_to_change_is_one(string prompt) =>
        Assert.True(ChangeOrder.IsClear(prompt));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("O que falta para criar o instalador?")]
    [InlineData("Corrija o login, mas antes: por que ele falha?")]
    [InlineData("Analise o projeto e veja o que corrigir")]
    [InlineData("Explique como a fila atualiza os jobs")]
    [InlineData("Crie um plano de resolução para a issue 49")]
    [InlineData("Crie uma lista das pendências")]
    [InlineData("Create a summary of the architecture")]
    [InlineData("Adicione contexto sobre a fila, sem alterar nada")]
    [InlineData("Update me on the open issues")]
    [InlineData("criação de arquivos no Windows")]
    public void Anything_that_may_be_answered_in_text_is_not(string? prompt) =>
        Assert.False(ChangeOrder.IsClear(prompt));
}
