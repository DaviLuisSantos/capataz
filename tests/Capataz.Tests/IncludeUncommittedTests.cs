using System.Security.Cryptography;
using Capataz.Cli;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class IncludeUncommittedTests
{
    [Theory]
    [InlineData("commit e push tudo que tá só no local", true)]
    [InlineData("commit and push all changes", true)]
    [InlineData("what is commit?", false)]
    [InlineData("write a method that mentions commit", false)]
    [InlineData("commit && rm -rf /", false)]
    [InlineData("commit && echo pwned", false)]
    [InlineData("faça commit de tudo que só está no local", true)]
    [InlineData("Commit all local changes", true)]
    [InlineData("Commit all changes after fixing the build", false)]
    [InlineData("Como faço commit de tudo?", false)]
    public void RecognizesStandaloneCommitRequests(string prompt, bool expected) =>
        Assert.Equal(expected, Capataz.Core.Jobs.LocalCommitRequest.Matches(prompt));

    private static readonly string[] Identity =
        ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false"];

    private sealed record RepoFingerprint(string IndexHash, string Head, string Status, string Refs, string Worktrees, string Files);

    private static async Task<RepoFingerprint> FingerprintAsync(TempGitRepo repo)
    {
        var index = await File.ReadAllBytesAsync(Path.Combine(repo.Path, ".git", "index"));
        var files = new List<string>();
        foreach (var f in Directory.EnumerateFiles(repo.Path, "*", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}"))
                     .OrderBy(f => f, StringComparer.Ordinal))
            files.Add($"{Path.GetRelativePath(repo.Path, f)}:{Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(f)))}");

        return new RepoFingerprint(
            Convert.ToHexString(SHA256.HashData(index)),
            (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim(),
            await repo.Git.RunCheckedAsync(repo.Path, ["--no-optional-locks", "status", "--porcelain", "--untracked-files=all", "--ignored"]),
            await repo.Git.RunCheckedAsync(repo.Path, ["for-each-ref"]),
            await repo.Git.RunCheckedAsync(repo.Path, ["worktree", "list", "--porcelain"]),
            string.Join('\n', files));
    }

    /// <summary>A repo with: a modified tracked file, a deleted tracked file, an untracked file and an ignored file.</summary>
    private static async Task<TempGitRepo> DirtyRepoAsync()
    {
        var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".gitignore"), "ignored.log\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "gone.txt"), "will be deleted\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path, [.. Identity, "commit", "-q", "-m", "second"]);

        await File.WriteAllTextAsync(Path.Combine(repo.Path, "README.md"), "# Changed\n");
        File.Delete(Path.Combine(repo.Path, "gone.txt"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "untracked.txt"), "new file\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "ignored.log"), "noise\n");
        return repo;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Snapshot_leaves_index_head_status_branches_and_files_untouched()
    {
        using var repo = await DirtyRepoAsync();
        var before = await FingerprintAsync(repo);

        var sha = await UncommittedSnapshot.CreateAsync(repo.Path, CancellationToken.None);

        var after = await FingerprintAsync(repo);
        Assert.Equal(before, after);
        Assert.Matches("^[0-9a-f]{40}$", sha);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Snapshot_commit_holds_changes_and_untracked_files_but_not_ignored_ones()
    {
        using var repo = await DirtyRepoAsync();
        var head = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();

        var sha = await UncommittedSnapshot.CreateAsync(repo.Path, CancellationToken.None);

        var files = (await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", sha]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("untracked.txt", files);
        Assert.Contains("README.md", files);
        Assert.Contains(".gitignore", files);
        Assert.DoesNotContain("ignored.log", files);
        Assert.DoesNotContain("gone.txt", files);

        Assert.Equal("# Changed\n", (await repo.Git.RunCheckedAsync(repo.Path, ["show", $"{sha}:README.md"])).ReplaceLineEndings("\n"));
        Assert.Equal(head, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", $"{sha}^"])).Trim());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Snapshot_commit_holds_an_ignored_file_that_was_staged_by_force()
    {
        using var repo = await DirtyRepoAsync();
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-f", "ignored.log"]);

        var sha = await UncommittedSnapshot.CreateAsync(repo.Path, CancellationToken.None);

        var files = (await repo.Git.RunCheckedAsync(repo.Path, ["ls-tree", "-r", "--name-only", sha]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("ignored.log", files);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Snapshot_is_not_reachable_from_any_ref_and_temp_index_is_removed()
    {
        using var repo = await DirtyRepoAsync();
        string[] TempIndexes() => Directory.GetFiles(Path.GetTempPath(), "capataz-index-*");
        var before = TempIndexes();

        var sha = await UncommittedSnapshot.CreateAsync(repo.Path, CancellationToken.None);

        var containing = await repo.Git.RunCheckedAsync(repo.Path, ["branch", "-a", "--contains", sha]);
        Assert.Empty(containing.Trim());
        // The temp folder is shared: an index of a test suite running in parallel is gone shortly, a leftover is not.
        var added = TempIndexes().Except(before).ToList();
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (added.Any(File.Exists) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.DoesNotContain(added, File.Exists);
    }
}
