using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class WorktreeAssetsTests
{
    [Fact]
    public void A_large_input_is_linked_when_the_link_works_and_copied_when_it_does_not()
    {
        using var source = new TempDir("capataz-assets-src");
        using var worktree = new TempDir("capataz-assets-wt");
        Directory.CreateDirectory(Path.Combine(source.Path, "media"));
        File.WriteAllText(Path.Combine(source.Path, "media", "a.bin"), "a");
        File.WriteAllText(Path.Combine(source.Path, "media", "b.bin"), "b");

        var sync = WorktreeAssets.Sync(source.Path, worktree.Path, ["media/a.bin", "media/b.bin", "missing.bin"],
            (existing, created) =>
            {
                if (!existing.EndsWith("a.bin", StringComparison.Ordinal))
                    return false;
                File.WriteAllText(created, "linked");
                return true;
            });

        Assert.Equal(["media/a.bin"], sync.Linked);
        Assert.Equal(["media/b.bin"], sync.Copied);
        Assert.Equal("b", File.ReadAllText(Path.Combine(worktree.Path, "media", "b.bin")));
    }

    [Fact]
    public void A_worktree_that_is_written_gets_copies_and_a_changed_original_behind_a_link_is_named()
    {
        using var folder = new TempDir("capataz-assets-src");
        using var git = new TempDir("capataz-assets-git");
        using var worktree = new TempDir("capataz-assets-wt");
        File.WriteAllText(Path.Combine(folder.Path, ".git"), $"gitdir: {git.Path}");
        File.WriteAllText(Path.Combine(git.Path, "capataz-folder"), "");
        File.WriteAllLines(Path.Combine(git.Path, "capataz-large-files"), ["small.bin", "big.bin"]);
        File.WriteAllText(Path.Combine(folder.Path, "small.bin"), "small");
        File.WriteAllBytes(Path.Combine(folder.Path, "big.bin"), new byte[1024 * 1024 + 1]);

        var originals = new LinkedOriginals();
        WorktreeAssets.SyncAdoptedForWriting(folder.Path, worktree.Path, new PlainFolderOptions { MaxCopiedFileMb = 1 }, originals);
        File.WriteAllText(Path.Combine(worktree.Path, "small.bin"), "edited");

        Assert.Equal("small", File.ReadAllText(Path.Combine(folder.Path, "small.bin")));
        Assert.Null(originals.Damage());

        File.WriteAllText(Path.Combine(worktree.Path, "big.bin"), "overwritten");

        Assert.StartsWith("original file changed during the run: big.bin (", originals.Damage());
    }

    [Fact]
    public void A_file_that_cannot_be_copied_is_linked_and_nothing_partial_is_left_when_that_fails_too()
    {
        using var source = new TempDir("capataz-assets-src");
        using var worktree = new TempDir("capataz-assets-wt");
        File.WriteAllText(Path.Combine(source.Path, "a.bin"), "a");
        using var inUse = new FileStream(Path.Combine(source.Path, "a.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var sync = WorktreeAssets.Sync(source.Path, worktree.Path, ["a.bin"], (_, _) => true, copyUpTo: 1024);

        Assert.Equal(["a.bin"], sync.Linked);
        Assert.Throws<IOException>(() => WorktreeAssets.Sync(source.Path, worktree.Path, ["a.bin"], (_, _) => false, copyUpTo: 1024));
        Assert.False(File.Exists(Path.Combine(worktree.Path, "a.bin")));
    }

    [Fact]
    public void A_file_already_in_the_worktree_is_left_alone()
    {
        using var source = new TempDir("capataz-assets-src");
        using var worktree = new TempDir("capataz-assets-wt");
        File.WriteAllText(Path.Combine(source.Path, "a.bin"), "origin");
        File.WriteAllText(Path.Combine(worktree.Path, "a.bin"), "mine");

        var sync = WorktreeAssets.Sync(source.Path, worktree.Path, ["a.bin"]);

        Assert.Empty(sync.Linked);
        Assert.Empty(sync.Copied);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(worktree.Path, "a.bin")));
    }

    [Fact]
    public void A_path_outside_the_folder_is_ignored()
    {
        using var root = new TempDir("capataz-assets-root");
        var source = Directory.CreateDirectory(Path.Combine(root.Path, "src")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "wt", "inner")).FullName;
        var outside = Path.Combine(root.Path, "outside.bin");
        File.WriteAllText(outside, "x");

        var sync = WorktreeAssets.Sync(source, worktree, ["../outside.bin", outside]);

        Assert.Empty(sync.Linked);
        Assert.Empty(sync.Copied);
        Assert.False(File.Exists(Path.Combine(root.Path, "wt", "outside.bin")));
    }

    [Fact]
    public async Task Deleting_a_worktree_leaves_the_attributes_of_an_original_it_links_to()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dir = new TempDir("capataz-assets-delete");
        var worktree = Directory.CreateDirectory(Path.Combine(dir.Path, "wt")).FullName;
        var original = Path.Combine(dir.Path, "big.bin");
        File.WriteAllText(original, "mine");
        Assert.True(WorktreeAssets.TryHardLink(original, Path.Combine(worktree, "big.bin")));
        // Set after the link: the entry of the other name in its folder may still show the old ones.
        const FileAttributes own = FileAttributes.ReadOnly | FileAttributes.Hidden;
        File.SetAttributes(original, own);
        var copy = Path.Combine(worktree, "copy.bin");
        File.WriteAllText(copy, "copy");
        File.SetAttributes(copy, own);

        var reaper = Build.Reaper();
        Assert.True(reaper.TryDiscard(worktree));
        await reaper.DrainAsync();

        Assert.Empty(Directory.GetDirectories(Path.Combine(dir.Path, WorktreeReaper.TrashFolder)));
        Assert.Equal(own, File.GetAttributes(original) & own);
        Assert.Equal("mine", File.ReadAllText(original));
        File.SetAttributes(original, FileAttributes.Normal);
    }

    [Fact]
    public async Task Deleting_a_junction_leaves_the_folder_it_points_to()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dir = new TempDir("capataz-assets-junction");
        var original = Path.Combine(Directory.CreateDirectory(Path.Combine(dir.Path, "target")).FullName, "mine.txt");
        File.WriteAllText(original, "mine");
        File.SetAttributes(original, FileAttributes.ReadOnly);
        var link = Path.Combine(dir.Path, "wt");
        var mklink = await ProcessRunner.RunAsync(
            Shell.Command($"mklink /J \"{link}\" \"{Path.GetDirectoryName(original)}\"", dir.Path), null, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(0, mklink.ExitCode);

        var reaper = Build.Reaper();
        Assert.True(reaper.TryDiscard(link));
        await reaper.DrainAsync();

        Assert.Empty(Directory.GetDirectories(Path.Combine(dir.Path, WorktreeReaper.TrashFolder)));
        Assert.True(File.Exists(original));
        File.SetAttributes(original, FileAttributes.Normal);
    }

    [Fact]
    public void A_hard_link_on_the_same_volume_shares_the_content()
    {
        using var dir = new TempDir("capataz-assets-link");
        var existing = Path.Combine(dir.Path, "a.bin");
        var created = Path.Combine(dir.Path, "b.bin");
        File.WriteAllText(existing, "one");

        Assert.True(WorktreeAssets.TryHardLink(existing, created));
        File.WriteAllText(existing, "two");

        Assert.Equal("two", File.ReadAllText(created));
    }
}
