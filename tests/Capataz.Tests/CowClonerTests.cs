using Capataz.Core.Config;
using Capataz.Core.Git;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CowClonerTests
{
    private static void Seed(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "node_modules", "pkg", "lib"));
        File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "index.js"), "module.exports = 1;\n");
        File.WriteAllBytes(Path.Combine(root, "node_modules", "pkg", "lib", "big.bin"), new byte[200_000]);
        File.WriteAllText(Path.Combine(root, "node_modules", "empty.txt"), "");
        Directory.CreateDirectory(Path.Combine(root, "node_modules", "emptydir"));
    }

    private static string[] Tree(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void CopyDirectories_fallback_copy_produces_identical_tree()
    {
        using var repo = new TempDir("capataz-cow-src");
        using var wt = new TempDir("capataz-cow-dst");
        Seed(repo.Path);
        CowCloner.ForceCopy = true;
        try
        {
            var stats = WorktreeSetup.CopyDirectories(repo.Path, wt.Path, ["node_modules", "missing"]);

            var s = Assert.Single(stats);
            Assert.Equal("node_modules", s.Directory);
            Assert.Equal("copy", s.Method);
            Assert.Equal(0, s.ClonedFiles);
            Assert.Equal(3, s.Files);
            Assert.Equal(200_000 + "module.exports = 1;\n".Length, s.Bytes);
            Assert.Equal(Tree(repo.Path), Tree(wt.Path));
            Assert.Equal(
                File.ReadAllBytes(Path.Combine(repo.Path, "node_modules", "pkg", "lib", "big.bin")),
                File.ReadAllBytes(Path.Combine(wt.Path, "node_modules", "pkg", "lib", "big.bin")));
        }
        finally
        {
            CowCloner.ForceCopy = false;
        }
    }

    [Fact]
    public void CopyDirectories_default_attempt_never_fails_and_copies_content_even_without_reflink_support()
    {
        using var repo = new TempDir("capataz-cow-src2");
        using var wt = new TempDir("capataz-cow-dst2");
        Seed(repo.Path);

        var stats = Assert.Single(WorktreeSetup.CopyDirectories(repo.Path, wt.Path, ["node_modules"]));

        Assert.Contains(stats.Method, new[] { "copy", "clone", "mixed" });
        Assert.Equal(Tree(repo.Path), Tree(wt.Path));
        Assert.Equal("module.exports = 1;\n", File.ReadAllText(Path.Combine(wt.Path, "node_modules", "pkg", "index.js")));
    }

    [Fact]
    public void CanTryClone_is_false_across_volumes_when_forced_off_and_never_throws()
    {
        using var repo = new TempDir("capataz-cow-det");
        CowCloner.ForceCopy = true;
        try { Assert.False(CowCloner.CanTryClone(repo.Path, repo.Path)); }
        finally { CowCloner.ForceCopy = false; }

        // On NTFS (the usual test machine) detection says no; on ReFS/Linux it may say yes. It must not throw.
        _ = CowCloner.CanTryClone(repo.Path, repo.Path);
    }

    [Fact]
    public void CopyDirectories_skips_links_instead_of_following_them()
    {
        using var repo = new TempDir("capataz-cow-link");
        using var wt = new TempDir("capataz-cow-linkdst");
        using var outside = new TempDir("capataz-cow-outside");
        File.WriteAllText(Path.Combine(outside.Path, "secret.txt"), "x");
        Directory.CreateDirectory(Path.Combine(repo.Path, "obj"));
        File.WriteAllText(Path.Combine(repo.Path, "obj", "a.txt"), "a");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(repo.Path, "obj", "escape"), outside.Path);
        }
        catch (Exception)
        {
            return; // no privilege to create symlinks on this machine
        }

        var stats = Assert.Single(WorktreeSetup.CopyDirectories(repo.Path, wt.Path, ["obj"]));

        Assert.Equal(1, stats.SkippedLinks);
        Assert.False(Directory.Exists(Path.Combine(wt.Path, "obj", "escape")));
        Assert.True(File.Exists(Path.Combine(wt.Path, "obj", "a.txt")));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/abs")]
    public void CopyDirectories_rejects_escaping_paths(string bad)
    {
        using var repo = new TempDir("capataz-cow-sec");
        using var wt = new TempDir("capataz-cow-secdst");

        Assert.Throws<InvalidOperationException>(() => WorktreeSetup.CopyDirectories(repo.Path, wt.Path, [bad]));
    }

    [Fact]
    public async Task Option_off_changes_nothing_and_option_on_reports_stats()
    {
        using var repo = new TempDir("capataz-cow-opt");
        using var wt = new TempDir("capataz-cow-optdst");
        Seed(repo.Path);

        Assert.False(WorktreeSetup.HasWork(new RepoConfig(null, null, null), forVerify: false));
        var off = await WorktreeSetup.RunAsync(repo.Path, wt.Path, null, null, 30);
        Assert.True(off.Succeeded);
        Assert.Null(off.Directories);
        Assert.False(Directory.Exists(Path.Combine(wt.Path, "node_modules")));

        var cfg = new RepoConfig(null, null, null, CopyDirectories: ["node_modules"]);
        Assert.True(WorktreeSetup.HasWork(cfg, forVerify: false));
        var on = await WorktreeSetup.RunAsync(repo.Path, wt.Path, null, null, 30, copyDirectories: cfg.CopyDirectories);
        Assert.True(on.Succeeded);
        var stats = Assert.Single(on.Directories!);
        Assert.Equal(3, stats.Files);
        Assert.True(Directory.Exists(Path.Combine(wt.Path, "node_modules", "pkg")));
    }

    [Fact]
    public void Files_already_in_the_worktree_are_not_copied_again()
    {
        using var repo = new TempDir("capataz-cow-again");
        using var wt = new TempDir("capataz-cow-againdst");
        Seed(repo.Path);
        WorktreeSetup.CopyDirectories(repo.Path, wt.Path, ["node_modules"]);
        File.WriteAllText(Path.Combine(wt.Path, "node_modules", "pkg", "index.js"), "changed");

        var stats = Assert.Single(WorktreeSetup.CopyDirectories(repo.Path, wt.Path, ["node_modules"]));

        Assert.Equal(3, stats.Files);
        Assert.Equal(2, stats.UnchangedFiles);
        Assert.Equal("module.exports = 1;\n", File.ReadAllText(Path.Combine(wt.Path, "node_modules", "pkg", "index.js")));
    }

    [Fact]
    public void A_removed_worktree_leaves_its_folder_to_the_next_one_without_what_the_worker_changed()
    {
        using var repo = new TempDir("capataz-shelf-src");
        using var data = new TempDir("capataz-shelf-dst");
        Seed(repo.Path);
        File.WriteAllText(Path.Combine(repo.Path, ".capataz.json"), """{ "copyDirectories": ["node_modules"] }""");
        var first = Path.Combine(data.Path, "task-1");
        WorktreeSetup.CopyDirectories(repo.Path, first, ["node_modules"]);
        var modules = Path.Combine(first, "node_modules");
        File.WriteAllText(Path.Combine(modules, "pkg", "index.js"), "changed");
        File.Delete(Path.Combine(modules, "empty.txt"));
        Directory.CreateDirectory(Path.Combine(modules, "added"));
        File.WriteAllText(Path.Combine(modules, "added", "x.js"), "x");

        DependencyShelf.Keep(repo.Path, first, Build.Reaper());
        Assert.False(Directory.Exists(modules));
        // Several at once: one of them gets the folder, the others copy.
        var next = Enumerable.Range(2, 6).Select(i => Path.Combine(data.Path, $"task-{i}")).ToArray();
        var reused = new int[next.Length];
        Parallel.For(0, next.Length, i =>
            reused[i] = WorktreeSetup.CopyDirectories(repo.Path, next[i], ["node_modules"])[0].UnchangedFiles);

        Assert.Equal(1, reused.Sum());
        Assert.All(next, worktree =>
        {
            Assert.Equal(Tree(Path.Combine(repo.Path, "node_modules")), Tree(Path.Combine(worktree, "node_modules")));
            Assert.Equal("module.exports = 1;\n", File.ReadAllText(Path.Combine(worktree, "node_modules", "pkg", "index.js")));
        });
    }

    [Fact]
    public async Task A_kept_folder_nobody_took_for_a_week_is_discarded()
    {
        using var data = new TempDir("capataz-shelf-old");
        var shelf = Path.Combine(data.Path, DependencyShelf.Folder);
        var old = Directory.CreateDirectory(Path.Combine(shelf, "k-old")).FullName;
        var recent = Directory.CreateDirectory(Path.Combine(shelf, "k-recent")).FullName;
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        var reaper = Build.Reaper();

        DependencyShelf.DiscardExpired(data.Path, reaper);
        await reaper.DrainAsync();

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public void A_folder_the_worker_replaced_with_a_link_is_not_kept()
    {
        using var repo = new TempDir("capataz-shelf-link");
        using var data = new TempDir("capataz-shelf-linkdst");
        Seed(repo.Path);
        File.WriteAllText(Path.Combine(repo.Path, ".capataz.json"), """{ "copyDirectories": ["node_modules"] }""");
        var first = Directory.CreateDirectory(Path.Combine(data.Path, "task-1")).FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(first, "node_modules"), Path.Combine(repo.Path, "node_modules"));
        }
        catch (Exception)
        {
            return; // no privilege to create symlinks on this machine
        }

        DependencyShelf.Keep(repo.Path, first, Build.Reaper());

        Assert.False(Directory.Exists(DependencyShelf.For(first)));
        Assert.True(File.Exists(Path.Combine(repo.Path, "node_modules", "pkg", "index.js")));
    }

    [Fact]
    public void Bringing_a_kept_folder_in_line_does_not_write_through_a_hard_link()
    {
        // pnpm fills node_modules with hard links to its global store: overwriting one in place would change the store.
        if (!OperatingSystem.IsWindows())
            return;
        using var repo = new TempDir("capataz-shelf-hard");
        using var data = new TempDir("capataz-shelf-harddst");
        Seed(repo.Path);
        WorktreeSetup.CopyDirectories(repo.Path, data.Path, ["node_modules"]);
        var store = Path.Combine(data.Path, "store.js");
        File.WriteAllText(store, "from the store");
        var linked = Path.Combine(data.Path, "node_modules", "pkg", "index.js");
        File.Delete(linked);
        Assert.True(CreateHardLinkW(linked, store, IntPtr.Zero));

        WorktreeSetup.CopyDirectories(repo.Path, data.Path, ["node_modules"]);

        Assert.Equal("from the store", File.ReadAllText(store));
        Assert.Equal("module.exports = 1;\n", File.ReadAllText(linked));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
