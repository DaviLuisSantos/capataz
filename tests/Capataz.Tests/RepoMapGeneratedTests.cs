using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class RepoMapGeneratedTests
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
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "generated"]);
        return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Generated_files_are_omitted_from_listing()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Form.Designer.cs", "namespace N;\npublic sealed class Form {}\n"),
            ("src/Generated.g.cs", "namespace N;\npublic sealed class Generated {}\n"),
            ("web/app.min.js", "const x=1;\n"),
            ("src/App.cs", "namespace N;\npublic sealed class App {}\n"),
            ("web/app.js", "export function load() {}\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("src: App.cs", map);
        Assert.Contains("web: app.js", map);
        Assert.DoesNotContain("Form.Designer.cs", map);
        Assert.DoesNotContain("Generated.g.cs", map);
        Assert.DoesNotContain("app.min.js", map);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Generated_files_are_omitted_from_public_symbols()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Form.Designer.cs", "namespace N;\npublic sealed class Form {}\n"),
            ("src/Generated.g.cs", "namespace N;\npublic sealed class Generated {}\n"),
            ("src/App.cs", "namespace N;\npublic sealed class App {}\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("Public symbols:", map);
        Assert.Contains("src/App.cs:\n  public sealed class App", map);
        Assert.DoesNotContain("Form.Designer.cs", map);
        Assert.DoesNotContain("Generated.g.cs", map);
    }
}
