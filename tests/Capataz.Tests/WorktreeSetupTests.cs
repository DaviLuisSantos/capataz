using Capataz.Core.Config;
using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeSetupTests
{
    [Fact]
    public void CopyFiles_copies_valid_relative_files_and_skips_missing_optional_ones()
    {
        using var repo = new TempDir("capataz-repo-src");
        using var wt = new TempDir("capataz-wt-dst");
        File.WriteAllText(Path.Combine(repo.Path, ".env.local"), "PORT=5000\n");
        Directory.CreateDirectory(Path.Combine(repo.Path, "config"));
        File.WriteAllText(Path.Combine(repo.Path, "config", "local.json"), "{}\n");

        var copied = WorktreeSetup.CopyFiles(repo.Path, wt.Path, [".env.local", "config/local.json", "missing.txt"]);

        Assert.Equal([".env.local", "config/local.json"], copied);
        Assert.Equal("PORT=5000\n", File.ReadAllText(Path.Combine(wt.Path, ".env.local")));
        Assert.Equal("{}\n", File.ReadAllText(Path.Combine(wt.Path, "config", "local.json")));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("sub/../../outside.txt")]
    [InlineData("/etc/passwd")]
    public void CopyFiles_rejects_path_traversal_and_absolute_paths(string malicious)
    {
        using var repo = new TempDir("capataz-repo-sec");
        using var wt = new TempDir("capataz-wt-sec");

        Assert.Throws<InvalidOperationException>(() =>
            WorktreeSetup.CopyFiles(repo.Path, wt.Path, [malicious]));
    }

    [Fact]
    public async Task RunAsync_executes_setup_command_and_reports_failure()
    {
        using var repo = new TempDir("capataz-hook-repo");
        using var wt = new TempDir("capataz-hook-wt");

        var ok = await WorktreeSetup.RunAsync(repo.Path, wt.Path, null, "echo ready > hook.txt", 30);
        Assert.True(ok.Succeeded);
        Assert.True(File.Exists(Path.Combine(wt.Path, "hook.txt")));

        var bad = await WorktreeSetup.RunAsync(repo.Path, wt.Path, null, "exit 2", 30);
        Assert.False(bad.Succeeded);
        Assert.NotNull(bad.Error);
    }

    [Fact]
    public void RepoConfig_load_reads_worktree_hook_fields_and_preserves_old_files()
    {
        using var dir = new TempDir("capataz-repocfg");
        File.WriteAllText(Path.Combine(dir.Path, RepoConfig.FileName),
            """
            {
              "testCommand": "dotnet test",
              "copyFiles": [".env.local"],
              "setupCommand": "echo init",
              "beforeVerifyCommand": "echo pre-verify",
              "setupTimeoutSeconds": 45
            }
            """);

        var loaded = RepoConfig.Load(dir.Path)!;
        Assert.Equal("dotnet test", loaded.TestCommand);
        Assert.Equal([".env.local"], loaded.CopyFiles);
        Assert.Equal("echo init", loaded.SetupCommand);
        Assert.Equal("echo pre-verify", loaded.BeforeVerifyCommand);
        Assert.Equal(45, loaded.SetupTimeoutSeconds);
    }
}
