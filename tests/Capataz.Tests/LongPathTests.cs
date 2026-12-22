using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class LongPathTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Worktree_with_files_past_the_windows_path_limit_is_created_and_committed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-long");
        var name = new string('f', 150) + ".txt";
        await File.WriteAllTextAsync(Path.Combine(repo.Path, name), "one\n");
        var manager = new WorktreeManager(repo.Git, Build.Reaper());
        var initial = await manager.CommitAllAsync(repo.Path, "long file");
        // The worktree directory itself stays short enough to be a process working directory.
        var worktree = Path.Combine(data.Path, new string('w', 80));
        Assert.True(Path.Combine(worktree, name).Length > 260);

        await manager.CreateBranchWorktreeAsync(repo.Path, worktree, "capataz/long", initial!.Commit);
        await File.WriteAllTextAsync(Path.Combine(worktree, name), "two\n");
        var commit = await manager.CommitAllAsync(worktree, "edit");

        Assert.Equal([name], commit!.Files);
        await manager.RemoveWorktreeAsync(repo.Path, worktree);
        Assert.False(Directory.Exists(worktree));
    }
}
