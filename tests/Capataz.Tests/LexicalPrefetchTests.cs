using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class LexicalPrefetchTests
{
    [Fact]
    public void Terms_split_identifiers_and_drop_stopwords()
    {
        var terms = LexicalPrefetch.Terms("Corrija o JobPlanner quando o lead_timeout estoura");

        Assert.Contains("JobPlanner", terms);
        Assert.Contains("Planner", terms);
        Assert.Contains("lead_timeout", terms);
        Assert.Contains("timeout", terms);
        Assert.DoesNotContain("quando", terms);
    }

    [Fact]
    public async Task Files_that_match_rare_terms_rank_first()
    {
        using var repo = await TempGitRepo.CreateAsync();
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            await File.WriteAllTextAsync(Path.Combine(repo.Path, name), "widget\nwidget\nwidget\n");
        foreach (var name in new[] { "target.txt", "package-lock.json" })
            await File.WriteAllTextAsync(Path.Combine(repo.Path, name), "zebraQuark\nzebraQuark\nzebraQuark\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);

        var files = await LexicalPrefetch.RankAsync(repo.Path, "fix the zebraQuark widget", 8, CancellationToken.None);

        Assert.Equal(["target.txt", "a.txt", "b.txt", "c.txt"], files);
    }
}
