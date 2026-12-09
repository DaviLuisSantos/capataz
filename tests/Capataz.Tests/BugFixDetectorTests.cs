using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class BugFixDetectorTests
{
    [Theory]
    [InlineData("fix the login crash")]
    [InlineData("Fixed null reference when saving")]
    [InlineData("hotfix for the payment total")]
    [InlineData("corrigir o cálculo do frete")]
    [InlineData("Corrige a validação do CPF")]
    [InlineData("consertar a tela de login")]
    [InlineData("o app quebrou ao abrir, resolva")]
    [InlineData("crash on startup, please handle the null")]
    [InlineData("a busca não funciona, ajuste")]
    [InlineData("há um bug no login: trate o null")]
    [InlineData("exceção ao salvar, evite o erro")]
    [InlineData("regression in the parser, make it work again")]
    public void Detects_bug_fixes(string prompt) => Assert.True(BugFixDetector.IsBugFix(prompt, null));

    [Theory]
    [InlineData("corrigir typo no título")]
    [InlineData("arrumar imports")]
    [InlineData("add a new endpoint for reports")]
    [InlineData("fix lint warnings")]
    [InlineData("atualizar o README")]
    [InlineData("update the docs for the CLI")]
    [InlineData("formatar o código")]
    [InlineData("adicionar mensagem de erro amigável")]
    [InlineData("refactor the order service")]
    [InlineData("corrigir ortografia dos textos")]
    public void Does_not_flag_other_changes(string prompt) => Assert.False(BugFixDetector.IsBugFix(prompt, null));

    [Fact]
    public void A_bug_label_in_the_issues_counts()
    {
        var issues = "### #3 Algo (OPEN)\nLabels: enhancement, bug\ntexto";
        Assert.True(BugFixDetector.IsBugFix("implemente a #3", issues));
        Assert.False(BugFixDetector.IsBugFix("implemente a #3", "### #3 Algo (OPEN)\nLabels: enhancement\ntexto"));
        Assert.False(BugFixDetector.IsBugFix("implemente a #3", "### #3 bug report (OPEN)\ntexto"));
    }
}
