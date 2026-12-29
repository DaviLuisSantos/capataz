using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The commits of a job are kept outside refs/heads; the jobs of an earlier version still have branches.</summary>
public class JobRefsTests
{
    private const string Branch = "capataz/job-12345678/s1";

    private static async Task<string> GitAsync(string path, params string[] args) => (await new GitClient().RunCheckedAsync(path, args)).Trim();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_commits_of_a_worktree_survive_it_and_gc_without_a_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var temp = new TempDir("capataz-refs");
        var worktrees = new WorktreeManager(repo.Git, Build.Reaper());
        var path = Path.Combine(temp.Path, "w");

        await worktrees.CreateBranchWorktreeAsync(repo.Path, path, Branch, repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "a");
        var first = (await worktrees.CommitAllAsync(path, "first"))!.Commit;
        Assert.Equal(first, await worktrees.BranchTipAsync(repo.Path, Branch));
        // The worker commits by itself, and the server stops before it sees it.
        await GitAsync(path, "-c", "user.name=T", "-c", "user.email=t@localhost", "commit", "-q", "--allow-empty", "-m", "by the worker");
        var own = await GitAsync(path, "rev-parse", "HEAD");
        await worktrees.RemoveWorktreeAsync(repo.Path, path);
        await GitAsync(repo.Path, "reflog", "expire", "--expire=now", "--all");
        await GitAsync(repo.Path, "gc", "-q", "--prune=now");

        Assert.Equal(own, await worktrees.BranchTipAsync(repo.Path, Branch));
        Assert.Equal("main", await GitAsync(repo.Path, "branch", "--format=%(refname:short)"));
        // Taken up again, it goes on from there.
        await worktrees.CreateWorktreeOnBranchAsync(repo.Path, path, Branch);
        Assert.Equal(own, await GitAsync(path, "rev-parse", "HEAD"));
        await worktrees.RemoveWorktreeAsync(repo.Path, path);
        await worktrees.DeleteBranchAsync(repo.Path, Branch);
        Assert.False(await worktrees.BranchExistsAsync(repo.Path, Branch));
    }

    [Fact]
    public async Task A_job_of_an_earlier_version_goes_on_in_its_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var temp = new TempDir("capataz-refs");
        var worktrees = new WorktreeManager(repo.Git, Build.Reaper());
        var path = Path.Combine(temp.Path, "w");
        await GitAsync(repo.Path, "branch", Branch, repo.InitialCommit);

        await worktrees.CreateWorktreeOnBranchAsync(repo.Path, path, Branch);
        await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "a");
        var commit = (await worktrees.CommitAllAsync(path, "more"))!.Commit;
        await worktrees.RemoveWorktreeAsync(repo.Path, path);

        Assert.Equal(commit, await worktrees.BranchTipAsync(repo.Path, Branch));
        Assert.Equal($"refs/heads/{Branch}", await GitAsync(repo.Path, "for-each-ref", "--format=%(refname)", "refs/capataz", "refs/heads/capataz"));
    }
}
