using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeManagerTests
{
    [Fact]
    public async Task The_state_of_HyperFrames_is_not_committed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        Directory.CreateDirectory(Path.Combine(repo.Path, ".hyperframes", "artifacts"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".hyperframes", "history-id"), "1");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".hyperframes", "artifacts", "check.json"), "{}");
        Assert.Null(await wt.CommitAllAsync(repo.Path, "only state"));

        await File.WriteAllTextAsync(Path.Combine(repo.Path, "scene.html"), "<p>");
        Assert.Equal(["scene.html"], (await wt.CommitAllAsync(repo.Path, "scene"))!.Files);
    }

    [Fact]
    public async Task Detects_repositories()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var notRepo = new TempDir();
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        var sub = Directory.CreateDirectory(Path.Combine(repo.Path, "sub")).FullName;

        Assert.Equal(RealPath.Resolve(repo.Path), await wt.GetRepositoryRootAsync(repo.Path), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(RealPath.Resolve(repo.Path), await wt.GetRepositoryRootAsync(sub), ignoreCase: OperatingSystem.IsWindows());
        Assert.Null(await wt.GetRepositoryRootAsync(notRepo.Path));
        Assert.Null(await wt.GetRepositoryRootAsync(Path.Combine(notRepo.Path, "missing")));
        Assert.Equal(repo.InitialCommit, await wt.ResolveCommitAsync(repo.Path, "HEAD"));
        Assert.Null(await wt.ResolveCommitAsync(repo.Path, "no-such-ref"));
    }

    /// <summary>
    /// Issue #49: a <c>git worktree add -b</c> killed by a cancel leaves its registration locked, which
    /// <c>git worktree prune</c> keeps; the branch then stays "checked out" and <c>git branch -D</c> refuses it.
    /// The cancel is sent when the branch appears, so it lands while git is still checking the files out.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_cancelled_add_leaves_no_registration_and_its_branch_can_be_deleted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-wt-cancel");
        // Enough files that the checkout after the branch is made takes a while.
        for (var i = 0; i < 1000; i++)
            await File.WriteAllTextAsync(Path.Combine(repo.Path, $"f{i:D4}.txt"), new string('x', 200));
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "many"]);
        var head = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        // By its path, so that it is the real process, not the in-process git, that gets interrupted.
        var wt = new WorktreeManager(new GitClient(Capataz.Core.Processes.ExecutableResolver.Resolve("git")!), Build.Reaper());
        var registrations = Path.Combine(repo.Path, ".git", "worktrees");

        var interrupted = false;
        for (var attempt = 0; attempt < 5 && !interrupted; attempt++)
        {
            var branch = $"capataz/cancel-{attempt}";
            var path = Path.Combine(data.Path, $"t{attempt}");
            var refFile = Path.Combine(repo.Path, ".git", "refs", "heads", "capataz", $"cancel-{attempt}");
            using var cts = new CancellationTokenSource();
            var add = wt.CreateBranchWorktreeAsync(repo.Path, path, branch, head, cts.Token);
            while (!add.IsCompleted && !File.Exists(refFile))
                await Task.Delay(1);
            await cts.CancelAsync();
            try
            {
                await add;
                await wt.RemoveWorktreeAsync(repo.Path, path); // finished before the cancel: try again
            }
            catch (OperationCanceledException)
            {
                interrupted = await wt.BranchExistsAsync(repo.Path, branch);
                Assert.False(Directory.Exists(path), $"the working copy of {branch} is left");
                Assert.True(!Directory.Exists(registrations) || Directory.GetDirectories(registrations).Length == 0,
                    $"a registration of {branch} is left");
            }

            await wt.DeleteBranchAsync(repo.Path, branch);
            Assert.False(await wt.BranchExistsAsync(repo.Path, branch), $"branch {branch} could not be deleted");
        }

        Assert.True(interrupted, "no add was cancelled after its branch was made");
    }

    [Fact]
    public async Task Task_worktree_lifecycle_keeps_the_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-wt");
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Removing_a_worktree_with_linked_packages_keeps_every_file_of_the_repository()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-wt-links");
        WorktreeSetupTests.SeedPackages(repo.Path);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, ".capataz.json"), """{ "copyDirectories": ["node_modules"] }""");
        var reaper = Build.Reaper();
        var wt = new WorktreeManager(repo.Git, reaper);
        var path = Path.Combine(data.Path, "task");
        await wt.CreateBranchWorktreeAsync(repo.Path, path, "capataz/links", repo.InitialCommit);
        Assert.True(DirectoryLinks.TryLinkPackages(
            Path.Combine(repo.Path, "node_modules"), Path.Combine(path, "node_modules"), out _));

        await wt.RemoveWorktreeAsync(repo.Path, path);
        await reaper.DrainAsync();

        Assert.False(Directory.Exists(path));
        var trash = Path.Combine(data.Path, WorktreeReaper.TrashFolder);
        Assert.True(!Directory.Exists(trash) || Directory.GetDirectories(trash).Length == 0);
        // A folder with links is not kept for the next worktree.
        var shelf = Path.Combine(data.Path, DependencyShelf.Folder);
        Assert.True(!Directory.Exists(shelf) || Directory.GetDirectories(shelf).Length == 0);
        WorktreeSetupTests.AssertSourceIntact(repo.Path);
    }
}
