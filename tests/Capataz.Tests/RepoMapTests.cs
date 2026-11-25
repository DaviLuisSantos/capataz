using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class RepoMapTests
{
    private static async Task<string> CommitAsync(TempGitRepo repo, params string[] files)
    {
        foreach (var f in files)
        {
            var full = Path.Combine(repo.Path, f);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "x\n");
        }

        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A", "-f"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "more"]);
        return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    [Fact]
    public async Task Groups_by_folder_and_skips_ignored_folders_and_binaries()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitAsync(repo, "src/App.cs", "src/Util.cs", "bin/Debug/app.dll", "obj/x.cs",
            "node_modules/pkg/index.js", "dist/out.js", "vendor/lib.go", "assets/logo.png", "docs/guide.md");

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("src: App.cs, Util.cs", map);
        Assert.Contains("docs: guide.md", map);
        Assert.Contains(".: README.md", map);
        Assert.DoesNotContain("bin", map);
        Assert.DoesNotContain("obj", map);
        Assert.DoesNotContain("node_modules", map);
        Assert.DoesNotContain("dist", map);
        Assert.DoesNotContain("vendor", map);
        Assert.DoesNotContain("logo.png", map);
    }

    [Fact]
    public async Task Cuts_at_max_chars_with_remaining_count()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitAsync(repo, "a/one.cs", "a/two.cs", "b/three.cs", "c/four.cs", "d/five.cs");

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 40, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("... (+", map);
        Assert.Contains("arquivos)", map);
        Assert.True(map!.Split('\n')[0].Length <= 40);
    }

    [Fact]
    public async Task Returns_null_when_git_fails()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, "does-not-exist", 1000, CancellationToken.None);
        Assert.Null(map);
    }
}
