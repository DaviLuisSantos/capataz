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
    public void CommitsAndPushes(string prompt) => Assert.Equal(new LocalGitIntent(true, true), LocalGitIntent.Parse(prompt));

    [Theory]
    [InlineData("faça commit de tudo que só está no local")]
    [InlineData("Commit all local changes")]
    [InlineData("commit de tudo sem push")]
    public void OnlyCommits(string prompt) => Assert.Equal(new LocalGitIntent(true, false), LocalGitIntent.Parse(prompt));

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
    [InlineData("commit e push de tudo sem push")]
    [InlineData("write a method that mentions commit")]
    [InlineData("commit && rm -rf /")]
    [InlineData("commit && echo pwned")]
    [InlineData("Commit all changes after fixing the build")]
    [InlineData("corrige o build e faz commit e push")]
    [InlineData("push notifications")]
    public void LeavesTheRestToAnAgent(string prompt) => Assert.Null(LocalGitIntent.Parse(prompt));
}
