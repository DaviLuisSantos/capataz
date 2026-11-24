using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeManagerTests
{
    [Fact]
    public async Task Detects_repositories()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var notRepo = new TempDir();
        var wt = new WorktreeManager(repo.Git);
        var sub = Directory.CreateDirectory(Path.Combine(repo.Path, "sub")).FullName;

        Assert.Equal(RealPath.Resolve(repo.Path), await wt.GetRepositoryRootAsync(repo.Path), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(RealPath.Resolve(repo.Path), await wt.GetRepositoryRootAsync(sub), ignoreCase: OperatingSystem.IsWindows());
        Assert.Null(await wt.GetRepositoryRootAsync(notRepo.Path));
        Assert.Null(await wt.GetRepositoryRootAsync(Path.Combine(notRepo.Path, "missing")));
        Assert.Equal(repo.InitialCommit, await wt.ResolveCommitAsync(repo.Path, "HEAD"));
        Assert.Null(await wt.ResolveCommitAsync(repo.Path, "no-such-ref"));
    }

    [Fact]
    public async Task Task_worktree_lifecycle_keeps_the_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-wt");
        var wt = new WorktreeManager(repo.Git);
        var taskPath = Path.Combine(data.Path, "task");
        var verifyPath = Path.Combine(data.Path, "verify");

        await wt.CreateBranchWorktreeAsync(repo.Path, taskPath, "capataz/t1", repo.InitialCommit);
        Assert.True(File.Exists(Path.Combine(taskPath, "README.md")));

        Assert.Null(await wt.CommitAllAsync(taskPath, "nothing"));

        await File.WriteAllTextAsync(Path.Combine(taskPath, "new.txt"), "hello\n");
        await File.AppendAllTextAsync(Path.Combine(taskPath, "README.md"), "more\n");
        var commit = await wt.CommitAllAsync(taskPath, "capataz: change");
        Assert.NotNull(commit);
        Assert.Equal(["README.md", "new.txt"], commit!.Files.Order(StringComparer.Ordinal));

        // Clean verification worktree at the commit.
        await wt.CreateDetachedWorktreeAsync(repo.Path, verifyPath, commit.Commit);
        Assert.Equal("hello\n", (await File.ReadAllTextAsync(Path.Combine(verifyPath, "new.txt"))).Replace("\r\n", "\n"));
        await wt.RemoveWorktreeAsync(repo.Path, verifyPath);
        Assert.False(Directory.Exists(verifyPath));

        await wt.RemoveWorktreeAsync(repo.Path, taskPath);
        Assert.False(Directory.Exists(taskPath));
        Assert.True(await wt.BranchExistsAsync(repo.Path, "capataz/t1"));
        Assert.Equal(commit.Commit, await wt.ResolveCommitAsync(repo.Path, "capataz/t1"));

        var diff = await wt.DiffAsync(repo.Path, repo.InitialCommit, commit.Commit);
        Assert.Contains("+++ b/new.txt", diff);
        Assert.Contains("+hello", diff);

        // The main checkout is untouched.
        Assert.False(File.Exists(Path.Combine(repo.Path, "new.txt")));
        var worktrees = await repo.Git.RunCheckedAsync(repo.Path, ["worktree", "list", "--porcelain"]);
        Assert.Single(worktrees.Split('\n'), l => l.StartsWith("worktree "));
    }
}
