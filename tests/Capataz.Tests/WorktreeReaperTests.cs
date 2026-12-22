using Capataz.Core.Git;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

public class WorktreeReaperTests
{
    [Fact]
    public async Task A_removed_worktree_is_gone_at_once_and_deleted_later()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-reap");
        var release = new TaskCompletionSource();
        var reaper = new WorktreeReaper(NullLogger<WorktreeReaper>.Instance, async discarded =>
        {
            await release.Task;
            TempDir.Delete(discarded);
        });
        var wt = new WorktreeManager(repo.Git, reaper);
        var path = Path.Combine(data.Path, "task");
        await wt.CreateDetachedWorktreeAsync(repo.Path, path, repo.InitialCommit);

        await wt.RemoveWorktreeAsync(repo.Path, path);

        Assert.False(Directory.Exists(path));
        var trash = Path.Combine(data.Path, WorktreeReaper.TrashFolder);
        Assert.Single(Directory.GetDirectories(trash));
        AssertNotRegistered(repo);

        release.SetResult();
        await reaper.DrainAsync();

        Assert.Empty(Directory.GetDirectories(trash));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_renamed_is_deleted_in_place()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-reap");
        var reaper = Build.Reaper();
        var wt = new WorktreeManager(repo.Git, reaper);
        var path = Path.Combine(data.Path, "task");
        await wt.CreateDetachedWorktreeAsync(repo.Path, path, repo.InitialCommit);

        Task removal;
        // On Windows an open file blocks the rename and the delete, which is retried until it is closed.
        using (new FileStream(Path.Combine(path, "README.md"), FileMode.Open, FileAccess.Read, FileShare.None))
            removal = wt.RemoveWorktreeAsync(repo.Path, path);
        await removal;
        await reaper.DrainAsync();

        Assert.False(Directory.Exists(path));
        AssertNotRegistered(repo);
    }

    [Fact]
    public async Task Leftovers_are_swept_at_startup()
    {
        using var data = new TempDir("capataz-reap");
        var leftover = Path.Combine(data.Path, WorktreeReaper.TrashFolder, "task-old");
        Directory.CreateDirectory(leftover);
        await File.WriteAllTextAsync(Path.Combine(leftover, "file.txt"), "x");
        var reaper = Build.Reaper();

        reaper.SweepLeftovers(data.Path);
        await reaper.DrainAsync();

        Assert.False(Directory.Exists(leftover));
    }

    private static void AssertNotRegistered(TempGitRepo repo)
    {
        var registrations = Path.Combine(repo.Path, ".git", "worktrees");
        Assert.True(!Directory.Exists(registrations) || Directory.GetDirectories(registrations).Length == 0);
    }
}
