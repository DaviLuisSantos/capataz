using Capataz.Core.Orchestration;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The shared worktree of read-only runs: reused and reset between holders, with a fallback when busy.</summary>
public class SharedWorktreeTests
{
    private static async Task<string> GitAsync(TempGitRepo repo, string directory, params string[] args) =>
        (await repo.Git.RunCheckedAsync(directory,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", .. args])).Trim();

    private static async Task<string> CommitFileAsync(TempGitRepo repo, string name)
    {
        await File.WriteAllTextAsync(Path.Combine(repo.Path, name), name + "\n");
        await GitAsync(repo, repo.Path, "add", "-A");
        await GitAsync(repo, repo.Path, "commit", "-q", "-m", name);
        return await GitAsync(repo, repo.Path, "rev-parse", "HEAD");
    }

    /// <summary>A file in the worktree's git directory: it survives a reset but not a new worktree.</summary>
    private static async Task<string> MarkerAsync(TempGitRepo repo, string worktree) =>
        Path.Combine(await GitAsync(repo, worktree, "rev-parse", "--absolute-git-dir"), "capataz-test-marker");

    private static async Task<TaskState> AskAsync(CoreHarness harness, TempGitRepo repo)
    {
        var created = await harness.Tasks.CreateAsync(new CreateTaskRequest(
            repo.Path, "What is here?\n\n" + WorkerPrompts.ReadOnly, "fake-noop", "git status", 60, "HEAD"));
        TaskState? state = null;
        Assert.True(await harness.WaitUntilAsync(async () => (state = await harness.Tasks.GetAsync(created.Id))!.IsTerminal));
        return state!;
    }

    [Fact]
    public async Task A_second_question_reuses_the_worktree_and_sees_the_new_commit()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var shared = harness.Paths.QuestionWorktree(repo.Path);

        var first = await AskAsync(harness, repo);
        Assert.Equal("Nothing to do.", first.WorkerResult?.FinalMessage);
        Assert.Equal(shared, first.WorktreePath);
        Assert.False(await harness.Worktrees.BranchExistsAsync(repo.Path, first.Branch));
        Assert.True(Directory.Exists(shared));
        var marker = await MarkerAsync(repo, shared);
        await File.WriteAllTextAsync(marker, "kept");

        var head = await CommitFileAsync(repo, "later.txt");
        var second = await AskAsync(harness, repo);

        Assert.Equal(shared, second.WorktreePath);
        Assert.True(File.Exists(marker));
        Assert.True(File.Exists(Path.Combine(shared, "later.txt")));
        Assert.Equal(head, await GitAsync(repo, shared, "rev-parse", "HEAD"));
        Assert.False(Directory.Exists(harness.Paths.TaskWorktree(second.Id)));
    }

    [Fact]
    public async Task A_busy_worktree_makes_the_question_use_its_own()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();

        await using var held = await harness.QuestionWorktrees.TryAcquireAsync(repo.Path, repo.InitialCommit);
        Assert.NotNull(held);
        Assert.Null(await harness.QuestionWorktrees.TryAcquireAsync(repo.Path, repo.InitialCommit));

        var task = await AskAsync(harness, repo);

        Assert.Equal("Nothing to do.", task.WorkerResult?.FinalMessage);
        Assert.Equal(harness.Paths.TaskWorktree(task.Id), task.WorktreePath);
        Assert.False(Directory.Exists(harness.Paths.TaskWorktree(task.Id)));
        Assert.True(Directory.Exists(held.Path));
    }

    [Fact]
    public async Task Acquiring_again_removes_new_files_and_restores_changed_ones()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        string created, ignored, readme, original;
        await using (var lease = await harness.QuestionWorktrees.TryAcquireAsync(repo.Path, repo.InitialCommit))
        {
            Assert.NotNull(lease);
            readme = Path.Combine(lease.Path, "README.md");
            original = await File.ReadAllTextAsync(readme);
            created = Path.Combine(lease.Path, "new", "file.txt");
            ignored = Path.Combine(lease.Path, "ignored.log");
            Directory.CreateDirectory(Path.GetDirectoryName(created)!);
            await File.WriteAllTextAsync(created, "new\n");
            await File.WriteAllTextAsync(Path.Combine(lease.Path, ".gitignore"), "*.log\n");
            await File.WriteAllTextAsync(ignored, "log\n");
            await File.WriteAllTextAsync(readme, "changed\n");
        }

        await using var again = await harness.QuestionWorktrees.TryAcquireAsync(repo.Path, repo.InitialCommit);

        Assert.NotNull(again);
        Assert.False(File.Exists(created));
        Assert.False(File.Exists(ignored));
        Assert.Equal(original, await File.ReadAllTextAsync(readme));
        Assert.Equal("", await GitAsync(repo, again.Path, "status", "--porcelain", "--ignored"));
    }

    [Theory]
    [InlineData("git-file-missing")]
    [InlineData("git-file-broken")]
    [InlineData("folder-deleted")]
    [InlineData("index-locked")]
    [InlineData("add-interrupted")]
    public async Task A_broken_worktree_is_created_again(string damage)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        string path, marker;
        await using (var lease = await harness.QuestionWorktrees.TryAcquireAsync(repo.Path, repo.InitialCommit))
        {
            path = lease!.Path;
            marker = await MarkerAsync(repo, path);
        }
        await File.WriteAllTextAsync(marker, "old");
        var gitDir = Path.GetDirectoryName(marker)!;
        var gitFile = Path.Combine(path, ".git");
        switch (damage)
        {
            case "git-file-missing":
                Delete(gitFile);
                break;
            case "git-file-broken":
                Delete(gitFile);
                await File.WriteAllTextAsync(gitFile, "gitdir: nowhere\n");
                break;
            case "folder-deleted":
                TempDir.Delete(path);
                break;
            case "index-locked":
                await File.WriteAllTextAsync(Path.Combine(gitDir, "index.lock"), "");
                break;
            case "add-interrupted":
                await File.WriteAllTextAsync(Path.Combine(gitDir, "locked"), "initializing");
                Delete(gitFile);
                break;
        }
        var head = await CommitFileAsync(repo, "later.txt");

        await using var again = await harness.QuestionWorktrees.TryAcquireAsync(repo.Path, head);

        Assert.NotNull(again);
        Assert.Equal(path, again.Path);
        Assert.False(File.Exists(marker));
        Assert.True(File.Exists(Path.Combine(path, "later.txt")));
        Assert.Equal(head, await GitAsync(repo, path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task With_reuse_turned_off_a_question_uses_its_own_worktree()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        harness.Options.ReuseQuestionWorktree = false;

        var task = await AskAsync(harness, repo);

        Assert.Equal(harness.Paths.TaskWorktree(task.Id), task.WorktreePath);
        Assert.False(Directory.Exists(harness.Paths.QuestionWorktree(repo.Path)));
    }

    // Git marks its files read-only or hidden on Windows.
    private static void Delete(string file)
    {
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);
    }
}
