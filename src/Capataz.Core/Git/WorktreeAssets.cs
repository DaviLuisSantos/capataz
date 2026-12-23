using System.Runtime.InteropServices;

namespace Capataz.Core.Git;

public sealed record AssetSync(IReadOnlyList<string> Linked, IReadOnlyList<string> Copied);

/// <summary>
/// The files of the user's folder that a worktree reaches through a hard link, as they were when it was made. A link is the
/// same file, so whoever writes on it in place changes the original: nothing prevents that (the two share their attributes,
/// read-only included), but <see cref="Damage"/> tells.
/// </summary>
public sealed class LinkedOriginals
{
    private readonly List<(string File, FileInfo Before)> _files = [];

    internal void Add(string file, string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        _files.Add((file, info));
    }

    /// <summary>
    /// Why the run must not count: the originals whose size or last write time changed since they were linked; null when none
    /// did. They are too large to be hashed.
    /// </summary>
    public string? Damage()
    {
        var changed = _files
            .Where(f =>
            {
                var now = new FileInfo(f.Before.FullName);
                return !now.Exists || now.Length != f.Before.Length || now.LastWriteTimeUtc != f.Before.LastWriteTimeUtc;
            })
            .Select(f => f.File)
            .ToList();
        return changed.Count == 0
            ? null
            : $"{Prefix} {string.Join(", ", changed)} (too large to copy, so the worktree had a link to your file: check it, "
                + "and raise PlainFolders:MaxCopiedFileMb to work on a copy)";
    }

    public const string Prefix = "original file changed during the run:";
}

/// <summary>Brings into a worktree the files the folder keeps out of git, by hard link when possible.</summary>
public static class WorktreeAssets
{
    /// <summary>
    /// Gives the worktree of an adopted folder the large files its commits do not have; does nothing for any other
    /// repository. For a worktree that only verifies: one where a model or a command writes uses
    /// <see cref="SyncAdoptedForWriting"/>.
    /// </summary>
    public static void SyncAdopted(string repo, string worktree)
    {
        if (FolderAdoption.IsAdopted(repo))
            Sync(repo, worktree, FolderAdoption.LargeFiles(repo));
    }

    /// <summary>
    /// The same for a worktree where something writes: files up to <see cref="PlainFolderOptions.MaxCopiedFileMb"/> are
    /// copied, and the ones above it are linked and added to <paramref name="originals"/>, to be checked after the run.
    /// </summary>
    public static void SyncAdoptedForWriting(string repo, string worktree, PlainFolderOptions options, LinkedOriginals originals)
    {
        if (!FolderAdoption.IsAdopted(repo))
            return;
        var sync = Sync(repo, worktree, FolderAdoption.LargeFiles(repo), copyUpTo: options.MaxCopiedFileMb * 1024L * 1024L);
        foreach (var file in sync.Linked)
            originals.Add(file, Path.Combine(repo, file));
    }

    /// <param name="copyUpTo">Files up to this size, in bytes, are copied without trying a link.</param>
    public static AssetSync Sync(string sourceRoot, string worktree, IReadOnlyList<string> files,
        Func<string, string, bool>? link = null, long copyUpTo = -1)
    {
        link ??= TryHardLink;
        var linked = new List<string>();
        var copied = new List<string>();

        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file) || Path.IsPathRooted(file) || file.Split('/', '\\').Contains(".."))
                continue;

            var source = Path.Combine(sourceRoot, file);
            var target = Path.Combine(worktree, file);
            if (!File.Exists(source) || Path.Exists(target))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (new FileInfo(source).Length > copyUpTo && link(source, target))
            {
                linked.Add(file);
            }
            else
            {
                File.Copy(source, target);
                copied.Add(file);
            }
        }

        return new AssetSync(linked, copied);
    }

    public static bool TryHardLink(string existing, string created)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? WindowsNative.CreateHardLinkW(created, existing, IntPtr.Zero)
                : UnixNative.link(existing, created) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static class WindowsNative
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
    }

    private static class UnixNative
    {
        [DllImport("libc", SetLastError = true)]
        public static extern int link(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string existing,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string created);
    }
}
