using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class MergirafTests
{
    /// <summary>A merge driver that always resolves the conflict: writes "resolved" to the %A file and succeeds.</summary>
    private static string FakeDriver(TempDir dir)
    {
        var path = Path.Combine(dir.Path, "fake-mergiraf");
        File.WriteAllText(path, "#!/bin/sh\nprintf 'resolved\n' > \"$4\"\nexit 0\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path.Replace('\\', '/');
    }

    private static async Task BranchWithFileAsync(WorktreeManager wt, TempGitRepo repo, TempDir data, string branch, string file, string content)
    {
        var path = Path.Combine(data.Path, branch.Replace('/', '_'));
        await wt.CreateBranchWorktreeAsync(repo.Path, path, branch, repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, file), content);
        await wt.CommitAllAsync(path, "change");
        await wt.RemoveWorktreeAsync(repo.Path, path);
    }

    [Fact]
    public void Without_Mergiraf_there_is_no_extra_config()
    {
        var wt = new WorktreeManager(new GitClient());
        Assert.Empty(wt.MergeDriverConfig());
        Assert.Empty(new WorktreeManager(new GitClient()) { Mergiraf = "" }.MergeDriverConfig());
    }

    [Fact]
    public void Config_carries_the_driver_and_an_attributes_file_outside_the_repository()
    {
        using var data = new TempDir("capataz-mergiraf");
        var wt = new WorktreeManager(new GitClient()) { Mergiraf = FakeDriver(data) };
        var args = wt.MergeDriverConfig();

        Assert.Equal(6, args.Count);
        Assert.Equal("-c", args[0]);
        Assert.Equal("merge.mergiraf.name=mergiraf", args[1]);
        Assert.Equal("-c", args[2]);
        Assert.StartsWith("merge.mergiraf.driver=", args[3]);
        Assert.EndsWith(" merge --git %O %A %B -s %S -x %X -y %Y -p %P", args[3]);
        Assert.Equal("-c", args[4]);
        Assert.StartsWith("core.attributesFile=", args[5]);

        var attributes = args[5]["core.attributesFile=".Length..];
        var lines = File.ReadAllLines(attributes);
        foreach (var ext in new[] { "cs", "ts", "tsx", "js", "json", "py", "go", "rs", "yaml", "yml" })
            Assert.Contains($"*.{ext} merge=mergiraf", lines);
    }

    [Fact]
    public async Task StartMerge_uses_the_driver_to_resolve_a_conflict_without_touching_git_info_attributes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-mergiraf");
        var wt = new WorktreeManager(repo.Git) { Mergiraf = FakeDriver(data) };
        await BranchWithFileAsync(wt, repo, data, "capataz/x", "same.cs", "x\n");
        await BranchWithFileAsync(wt, repo, data, "capataz/y", "same.cs", "y\n");

        var integ = Path.Combine(data.Path, "integ");
        await wt.CreateBranchWorktreeAsync(repo.Path, integ, "capataz/integ", repo.InitialCommit);
        Assert.Empty(await wt.StartMergeAsync(integ, "capataz/x"));
        await wt.CommitMergeAsync(integ, "merge x");

        Assert.Empty(await wt.StartMergeAsync(integ, "capataz/y"));
        Assert.Equal("resolved\n", (await File.ReadAllTextAsync(Path.Combine(integ, "same.cs"))).Replace("\r\n", "\n"));
        await wt.CommitMergeAsync(integ, "merge y");

        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "info", "attributes")));
        await wt.RemoveWorktreeAsync(repo.Path, integ);
    }

    [Fact]
    public async Task MergeAsync_uses_the_driver_too()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-mergiraf");
        var wt = new WorktreeManager(repo.Git) { Mergiraf = FakeDriver(data) };
        await BranchWithFileAsync(wt, repo, data, "capataz/x", "same.cs", "x\n");
        await BranchWithFileAsync(wt, repo, data, "capataz/y", "same.cs", "y\n");

        var integ = Path.Combine(data.Path, "integ");
        await wt.CreateBranchWorktreeAsync(repo.Path, integ, "capataz/integ", repo.InitialCommit);
        var result = await wt.MergeAsync(integ, ["capataz/x", "capataz/y"]);

        Assert.True(result.Succeeded);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "info", "attributes")));
        await wt.RemoveWorktreeAsync(repo.Path, integ);
    }

    [Fact]
    public async Task Without_Mergiraf_the_conflict_stays()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-mergiraf");
        var wt = new WorktreeManager(repo.Git);
        await BranchWithFileAsync(wt, repo, data, "capataz/x", "same.cs", "x\n");
        await BranchWithFileAsync(wt, repo, data, "capataz/y", "same.cs", "y\n");

        var integ = Path.Combine(data.Path, "integ");
        await wt.CreateBranchWorktreeAsync(repo.Path, integ, "capataz/integ", repo.InitialCommit);
        Assert.Empty(await wt.StartMergeAsync(integ, "capataz/x"));
        await wt.CommitMergeAsync(integ, "merge x");
        Assert.Equal(["same.cs"], await wt.StartMergeAsync(integ, "capataz/y"));
        await wt.RemoveWorktreeAsync(repo.Path, integ);
    }

    [Fact]
    public void ResolveMergiraf_follows_the_option()
    {
        using var data = new TempDir("capataz-mergiraf");
        Assert.Null(WorktreeManager.ResolveMergiraf(null));
        Assert.Null(WorktreeManager.ResolveMergiraf(""));
        Assert.Null(WorktreeManager.ResolveMergiraf(Path.Combine(data.Path, "nao-existe")));
        var exe = FakeDriver(data);
        Assert.Equal(exe, WorktreeManager.ResolveMergiraf(exe));
    }
}
