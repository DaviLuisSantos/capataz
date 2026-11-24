using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeMergeTests
{
    private static async Task MakeBranchAsync(TempGitRepo repo, WorktreeManager wt, TempDir data, string branch, string file, string content)
    {
        var path = Path.Combine(data.Path, branch.Replace('/', '_'));
        await wt.CreateBranchWorktreeAsync(repo.Path, path, branch, repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, file), content);
        Assert.NotNull(await wt.CommitAllAsync(path, $"add {file}"));
        await wt.RemoveWorktreeAsync(repo.Path, path);
    }

    [Fact]
    public async Task Merges_several_branches_in_order()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git);
        await MakeBranchAsync(repo, wt, data, "capataz/a", "a.txt", "a\n");
        await MakeBranchAsync(repo, wt, data, "capataz/b", "b.txt", "b\n");

        var target = Path.Combine(data.Path, "target");
        await wt.CreateBranchWorktreeAsync(repo.Path, target, "capataz/c", repo.InitialCommit);
        var result = await wt.MergeAsync(target, ["capataz/a", "capataz/b"]);

        Assert.True(result.Succeeded);
        Assert.Null(result.ConflictBranch);
        Assert.Empty(result.ConflictFiles);
        Assert.Equal((await repo.Git.RunCheckedAsync(target, ["rev-parse", "HEAD"])).Trim(), result.HeadCommit);
        Assert.True(File.Exists(Path.Combine(target, "a.txt")));
        Assert.True(File.Exists(Path.Combine(target, "b.txt")));

        // Nothing to merge is a success at the current HEAD.
        var none = await wt.MergeAsync(target, []);
        Assert.True(none.Succeeded);
        Assert.Equal(result.HeadCommit, none.HeadCommit);
    }

    [Fact]
    public async Task Conflict_reports_branch_and_files_and_leaves_the_worktree_clean()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git);
        await MakeBranchAsync(repo, wt, data, "capataz/a", "x.txt", "from a\n");
        await MakeBranchAsync(repo, wt, data, "capataz/b", "x.txt", "from b\n");

        var target = Path.Combine(data.Path, "target");
        await wt.CreateBranchWorktreeAsync(repo.Path, target, "capataz/c", repo.InitialCommit);
        var result = await wt.MergeAsync(target, ["capataz/a", "capataz/b"]);

        Assert.False(result.Succeeded);
        Assert.Null(result.HeadCommit);
        Assert.Equal("capataz/b", result.ConflictBranch);
        Assert.Equal(["x.txt"], result.ConflictFiles);
        // The merge was aborted: no conflict markers, no pending merge; the first merge stays.
        Assert.Equal("", (await repo.Git.RunCheckedAsync(target, ["status", "--porcelain"])).Trim());
        Assert.Equal("from a\n", (await File.ReadAllTextAsync(Path.Combine(target, "x.txt"))).Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Unknown_branch_throws()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-merge");
        var wt = new WorktreeManager(repo.Git);
        var target = Path.Combine(data.Path, "target");
        await wt.CreateBranchWorktreeAsync(repo.Path, target, "capataz/c", repo.InitialCommit);

        await Assert.ThrowsAsync<GitException>(() => wt.MergeAsync(target, ["capataz/does-not-exist"]));
    }
}
