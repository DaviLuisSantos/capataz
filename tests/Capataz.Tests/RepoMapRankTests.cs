using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class RepoMapRankTests
{
    private static async Task<string> CommitContentAsync(TempGitRepo repo, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(repo.Path, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }

        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A", "-f"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "rank"]);
        return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    [Fact]
    public void Only_the_languages_present_in_the_tree_are_searched()
    {
        var csharpOnly = RepoMap.PresentLanguages(["src/App.cs", "src/Util.cs", "README.md", "app.csproj"]);
        var mixed = RepoMap.PresentLanguages(["src/App.cs", "web/app.tsx", "tools/run.py"]);

        Assert.Equal("cs", string.Join(",", csharpOnly));
        Assert.Equal("cs,ts,py", string.Join(",", mixed));
        Assert.Empty(RepoMap.PresentLanguages(["README.md", "docs/guide.md"]));
    }

    [Fact]
    public async Task Source_folders_come_before_test_folders_even_when_they_sort_after()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("a_tests/OneTests.cs", "public class OneTests {}\n"),
            ("z_src/One.cs", "public class One {}\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.True(map!.IndexOf("z_src: ", StringComparison.Ordinal) < map.IndexOf("a_tests: ", StringComparison.Ordinal));
        Assert.True(map.IndexOf("z_src/One.cs:", StringComparison.Ordinal) < map.IndexOf("a_tests/OneTests.cs:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_cut_drops_tests_before_sources()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("a_tests/OneTests.cs", "x\n"),
            ("z_src/One.cs", "x\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 40, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("z_src: One.cs", map);
        Assert.DoesNotContain("OneTests.cs", map);
        Assert.Contains("... (+", map);
    }

    [Fact]
    public async Task A_file_named_in_the_focus_moves_up_without_a_new_cache_entry()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("alpha/Zeta.cs", "x\n"),
            ("beta/Mu.cs", "x\n"));

        var plain = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, symbols: false);
        var focused = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, symbols: false, focus: "ajustar o Mu.cs");
        var plainAgain = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, symbols: false);

        Assert.True(plain!.IndexOf("alpha: ", StringComparison.Ordinal) < plain.IndexOf("beta: ", StringComparison.Ordinal));
        Assert.True(focused!.IndexOf("beta: ", StringComparison.Ordinal) < focused.IndexOf("alpha: ", StringComparison.Ordinal));
        Assert.Same(plain, plainAgain);
    }

    [Fact]
    public async Task A_symbol_named_in_the_focus_moves_its_file_up_in_the_outline()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Alpha.cs", "public class Alpha {}\n"),
            ("src/Beta.cs", "public class Beta {}\n"));

        var focused = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, focus: "mudar a classe Beta");

        Assert.NotNull(focused);
        Assert.True(focused!.IndexOf("src/Beta.cs:", StringComparison.Ordinal) < focused.IndexOf("src/Alpha.cs:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Files_cited_by_more_files_come_first_in_the_outline()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Lonely.cs", "public class Lonely {}\n"),
            ("src/Popular.cs", "public class Popular {}\n"),
            ("src/UserOne.cs", "public class UserOne { Popular p; }\n"),
            ("src/UserTwo.cs", "public class UserTwo { Popular p; }\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.True(map!.IndexOf("src/Popular.cs:", StringComparison.Ordinal) < map.IndexOf("src/Lonely.cs:", StringComparison.Ordinal));
    }
}
