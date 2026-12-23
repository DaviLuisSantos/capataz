using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class ChangeOrderTests
{
    [Theory]
    [InlineData("Quais cores o theme.typ define?", true)]
    [InlineData("Por que a capa ficou azul?", true)]
    [InlineData("How many pages does it have?", true)]
    [InlineData("Por que a capa ficou azul? Troque para verde.", false)]
    [InlineData("Por que a capa ficou azul? Pode trocar?", false)]
    [InlineData("Pode escrever um comunicado?", false)]
    [InlineData("Como combinado, escreva o comunicado", false)]
    [InlineData("Quem somos: escreva a página. Ficou claro?", false)]
    public void Only_a_single_sentence_that_asks_is_plainly_a_question(string prompt, bool expected) =>
        Assert.Equal(expected, ChangeOrder.IsPlainQuestion(prompt));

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
