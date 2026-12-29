using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class LocalGitIntentTests
{
    [Theory]
    [InlineData("faça commit e push de tudo que está só no local")]
    [InlineData("faça commit e push em tudo que tava só no local")]
    [InlineData("faça commmit e push de tudo")]
    [InlineData("commit e push de tudo que tava só no local")]
    [InlineData("comit e push tudo que tá só no local")]
    [InlineData("Commit and push all changes")]
    [InlineData("commit e push")]
    [InlineData("push de tudo")]
    [InlineData("commit all changes and push")]
    public void CommitsAndPushes(string prompt) => Assert.Equal(new LocalGitIntent(true, true), LocalGitIntent.Parse(prompt));

    [Theory]
    [InlineData("faça commit de tudo que só está no local")]
    [InlineData("Commit all local changes")]
    [InlineData("commit de tudo sem push")]
    public void OnlyCommits(string prompt) => Assert.Equal(new LocalGitIntent(true, false), LocalGitIntent.Parse(prompt));

    [Theory]
    [InlineData("commit do staged", false)]
    [InlineData("faça commit só do que está no stage", false)]
    [InlineData("faz o commit do que já está staged, por favor", false)]
    [InlineData("commit das alterações que estão no índice sem push", false)]
    [InlineData("Commit the staged changes", false)]
    [InlineData("commit only what's staged", false)]
    [InlineData("commit e push do staged", true)]
    [InlineData("commit staged changes and push", true)]
    public void CommitsOnlyTheIndex(string prompt, bool push) =>
        Assert.Equal(new LocalGitIntent(true, push, Staged: true), LocalGitIntent.Parse(prompt));

    [Theory]
    [InlineData("push dos commits locais")]
    [InlineData("só push")]
    [InlineData("git push")]
    public void OnlyPushes(string prompt) => Assert.Equal(new LocalGitIntent(false, true), LocalGitIntent.Parse(prompt));

    [Theory]
    [InlineData("what is commit?")]
    [InlineData("Como faço commit de tudo?")]
    [InlineData("não faça commit de tudo")]
    [InlineData("não faça push")]
    [InlineData("write a method that mentions commit")]
    [InlineData("push notifications")]
    [InlineData("faça push e pull.")]
    [InlineData("dá um pull, depois push por favor")]
    [InlineData("add push and email notifications")]
    [InlineData("crie os botões de pull, push e commit")]
    [InlineData("corrige o bug e não faça commit")]
    [InlineData("corrige a mensagem de commit e o título do PR")]
    [InlineData("explain the difference between add and commit")]
    public void LeavesTheRestToAnAgent(string prompt)
    {
        Assert.Null(LocalGitIntent.Parse(prompt));
        Assert.False(LocalGitIntent.IsMixed(prompt));
    }

    [Theory]
    [InlineData("faz o commit e corrige o bug")]
    [InlineData("commit e corrige o bug")]
    [InlineData("corrige o build e faz commit e push")]
    [InlineData("corrige o bug\nfaz commit de tudo")]
    [InlineData("fix the bug and commit")]
    [InlineData("Fix the login, then push")]
    [InlineData("Commit all changes after fixing the build")]
    [InlineData("commit do staged e depois roda os testes")]
    [InlineData("commit e push de tudo sem push")]
    [InlineData("commit de tudo com a mensagem ajustes")]
    [InlineData("commit do arquivo a.txt")]
    [InlineData("commit && rm -rf /")]
    [InlineData("commit && echo pwned")]
    public void RefusesWhatMixesGitWithSomethingElse(string prompt)
    {
        Assert.Null(LocalGitIntent.Parse(prompt));
        Assert.True(LocalGitIntent.IsMixed(prompt));
    }
}
