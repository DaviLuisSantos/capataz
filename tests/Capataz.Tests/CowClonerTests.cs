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
}
