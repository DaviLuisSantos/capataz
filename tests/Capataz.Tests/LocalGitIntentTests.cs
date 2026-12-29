using System.Text.Json;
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
    [InlineData("commit && rm -rf /")]
    [InlineData("commit && echo pwned")]
    public void RefusesWhatMixesGitWithSomethingElse(string prompt)
    {
        Assert.Null(LocalGitIntent.Parse(prompt));
        Assert.True(LocalGitIntent.IsMixed(prompt));
    }

    private sealed record Labeled(
        string Text, bool Commit = false, bool Push = false, bool Staged = false, string? Message = null, string[]? Files = null, string? Block = null);

    /// <summary>Requests as people type them, each with what it means. One without a label is work for an agent or a question.</summary>
    [Fact]
    public void Reads_the_labeled_requests()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "local-git-requests.json");
        var requests = JsonSerializer.Deserialize<Labeled[]>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var wrong = requests.Select(expected =>
        {
            var intent = LocalGitIntent.Parse(expected.Text);
            return (expected, read: new Labeled(expected.Text, intent?.Commit ?? false, intent?.Push ?? false, intent?.Staged ?? false,
                intent?.Message, intent?.Files, LocalGitIntent.BlockOf(expected.Text)));
        }).Where(x => JsonSerializer.Serialize(x.expected) != JsonSerializer.Serialize(x.read));

        Assert.Equal("", string.Join("\n", wrong.Select(x => $"{x.expected}\n  read as {x.read}")));
    }

    [Fact]
    public void Suggests_a_message_from_the_files()
    {
        Assert.Equal("Adiciona b.txt", LocalGitMessage.Suggest("commit de tudo", [('A', "src/b.txt")]));
        Assert.Equal("Update a.cs and b.cs", LocalGitMessage.Suggest("commit all changes", [('M', "a.cs"), ('A', "b.cs")]));
        Assert.Equal("Atualiza 4 arquivos em src/x", LocalGitMessage.Suggest("commit de tudo",
            [('M', "src/x/a"), ('M', "src/x/b"), ('D', "src/x/y/c"), ('M', "src/x/y/d")]));
    }
}
