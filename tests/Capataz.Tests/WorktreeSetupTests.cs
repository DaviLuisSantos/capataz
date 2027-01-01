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

    /// <summary>A node_modules of the repository: a package, a scoped one, the shims folder, a cache and a loose file.</summary>
    internal static void SeedPackages(string repo)
    {
        foreach (var file in PackageFiles.Append(".cache/entry.bin"))
        {
            var path = Path.Combine(repo, "node_modules", file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
    }

    internal static readonly string[] PackageFiles = ["pkg/index.js", "@scope/lib/index.js", ".bin/tool.cmd", ".package-lock.json"];

    internal static void AssertSourceIntact(string repo) =>
        Assert.All(PackageFiles.Append(".cache/entry.bin"), file =>
            Assert.Equal(file, File.ReadAllText(Path.Combine(repo, "node_modules", file))));

    [Fact]
    public void Materialize_turns_links_into_copies_that_can_be_written_without_touching_the_source()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = new TempDir("capataz-link-src");
        using var wt = new TempDir("capataz-link-dst");
        SeedPackages(repo.Path);
        var source = Path.Combine(repo.Path, "node_modules");
        var modules = Path.Combine(wt.Path, "node_modules");
        try
        {
            Assert.True(DirectoryLinks.TryLinkPackages(source, modules, out var linked));
            Assert.Equal(2, linked);
            Assert.True(DirectoryLinks.ContainsLinks(modules));
            Assert.False(Directory.Exists(Path.Combine(modules, ".cache")));

            DirectoryLinks.Materialize(source, modules);

            Assert.False(DirectoryLinks.ContainsLinks(modules));
            foreach (var file in PackageFiles)
                File.WriteAllText(Path.Combine(modules, file), "changed");
            AssertSourceIntact(repo.Path);
        }
        finally
        {
            DirectoryLinks.RemoveLinksUnder(wt.Path);
        }
    }

    [Fact]
    public void A_pnpm_layout_is_copied_instead_of_linked()
    {
        using var repo = new TempDir("capataz-link-pnpm");
        using var wt = new TempDir("capataz-link-pnpmdst");
        SeedPackages(repo.Path);
        Directory.CreateDirectory(Path.Combine(repo.Path, "node_modules", ".pnpm"));
        var modules = Path.Combine(wt.Path, "node_modules");

        Assert.False(DirectoryLinks.TryLinkPackages(Path.Combine(repo.Path, "node_modules"), modules, out _));
        Assert.False(Directory.Exists(modules));

        var stats = Assert.Single(WorktreeSetup.CopyDirectories(
            repo.Path, wt.Path, ["node_modules"], linkable: new HashSet<string> { modules }));
        Assert.Equal(0, stats.Linked);
        Assert.False(DirectoryLinks.ContainsLinks(modules));
        Assert.Equal("pkg/index.js", File.ReadAllText(Path.Combine(modules, "pkg", "index.js")));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Packages_are_linked_only_in_ignored_folders_of_a_task_that_does_not_change_them()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-link-run");
        SeedPackages(repo.Path);
        var worktrees = new WorktreeManager(repo.Git, Build.Reaper());

        async Task<DirectoryCloneStats> SetUpAsync(string name, bool ignored, params string[] declared)
        {
            var path = Path.Combine(data.Path, name);
            await worktrees.CreateDetachedWorktreeAsync(repo.Path, path, repo.InitialCommit);
            File.WriteAllText(Path.Combine(path, ".gitignore"), ignored ? "node_modules/\n" : "!node_modules/\n");
            var outcome = await WorktreeSetup.RunAsync(
                repo.Path, path, null, null, 30, linkDirectories: ["node_modules"], link: true, declaredFiles: declared);
            Assert.True(outcome.Succeeded, outcome.Error);
            return Assert.Single(outcome.Directories!);
        }

        try
        {
            Assert.Equal(2, (await SetUpAsync("ignored", ignored: true, "src/a.ts")).Linked);
            Assert.Equal(2, (await SetUpAsync("undeclared", ignored: true)).Linked);
            Assert.Equal(0, (await SetUpAsync("manifest", ignored: true, "web/package.json")).Linked);
            Assert.Equal(0, (await SetUpAsync("tracked", ignored: false)).Linked);
        }
        finally
        {
            DirectoryLinks.RemoveLinksUnder(data.Path);
        }
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), true)]
    [InlineData(unchecked((int)0x80070020), false)]
    public void A_full_disk_is_told_apart_from_a_failed_setup(int code, bool full)
    {
        var error = new AggregateException(new IOException("copy", code));

        Assert.Equal(full, WorktreeSetup.IsDiskFull(error));
    }
}
