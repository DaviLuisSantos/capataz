using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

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
            : $"{Prefix} {string.Join(", ", changed)} (the worktree had a link to your file, not a copy. This run, another one or "
                + "you may have changed it: check the file. PlainFolders:MaxCopiedFileMb is the largest size that is copied)";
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
    public static void SyncAdopted(string repo, string worktree, CancellationToken ct = default)
    {
        if (FolderAdoption.IsAdopted(repo))
            Sync(repo, worktree, FolderAdoption.LargeFiles(repo), ct: ct);
    }

    /// <summary>
    /// The same for a worktree where something writes: files up to <see cref="PlainFolderOptions.MaxCopiedFileMb"/> are
    /// copied, and the ones above it are linked and added to <paramref name="originals"/>, to be checked after the run.
    /// </summary>
    public static void SyncAdoptedForWriting(string repo, string worktree, PlainFolderOptions options, LinkedOriginals originals,
        CancellationToken ct = default)
    {
        if (!FolderAdoption.IsAdopted(repo))
            return;
        var sync = Sync(repo, worktree, FolderAdoption.LargeFiles(repo), copyUpTo: options.MaxCopiedFileMb * 1024L * 1024L, ct: ct);
        foreach (var file in sync.Linked)
            originals.Add(file, Path.Combine(repo, file));
    }

    /// <param name="copyUpTo">Files up to this size, in bytes, are copied, and linked only when the copy fails.</param>
    /// <exception cref="IOException">A file could be neither linked nor copied.</exception>
    public static AssetSync Sync(string sourceRoot, string worktree, IReadOnlyList<string> files,
        Func<string, string, bool>? link = null, long copyUpTo = -1, CancellationToken ct = default)
    {
        link ??= TryHardLink;
        var linked = new List<string>();
        var copied = new List<string>();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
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
            else if (CopyOrLink(source, target, link))
            {
                copied.Add(file);
            }
            else
            {
                linked.Add(file);
            }
        }

        return new AssetSync(linked, copied);
    }

    /// <summary>True when copied; false when the copy failed (disk full, file in use) and a link took its place.</summary>
    private static bool CopyOrLink(string source, string target, Func<string, string, bool> link)
    {
        try
        {
            File.Copy(source, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A copy cut short would pass for the whole file.
            File.Delete(target);
            if (link(source, target))
                return false;
            throw;
        }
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

    /// <summary>
    /// Deletes this name of a read-only file and leaves its attributes, which its other hard links share. Where the disk cannot
    /// (FAT, an old Windows), clears them, but only for a file with no other name.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void DeleteReadOnly(string path)
    {
        var full = Path.GetFullPath(path);
        // Without the prefix the call stops at 260 characters.
        using var file = WindowsNative.CreateFileW(full.StartsWith(@"\\", StringComparison.Ordinal) ? full : @"\\?\" + full,
            WindowsNative.Delete | WindowsNative.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            WindowsNative.OpenReparsePoint, IntPtr.Zero);
        if (file.IsInvalid)
            throw new IOException($"Could not open '{path}' to delete it.", Marshal.GetHRForLastWin32Error());
        var how = WindowsNative.DispositionDelete | WindowsNative.DispositionPosix | WindowsNative.DispositionIgnoreReadOnly;
        if (WindowsNative.SetFileInformationByHandle(file, WindowsNative.FileDispositionInfoEx, ref how, sizeof(uint)))
            return;
        var error = Marshal.GetHRForLastWin32Error();
        if (!WindowsNative.GetFileInformationByHandle(file, out var info) || info.NumberOfLinks != 1)
            throw new IOException($"Could not delete the read-only file '{path}'.", error);
        File.SetAttributes(path, FileAttributes.Normal);
    }

    private static class WindowsNative
    {
        public const uint Delete = 0x10000, ReadAttributes = 0x80, OpenReparsePoint = 0x200000;
        public const uint DispositionDelete = 0x1, DispositionPosix = 0x2, DispositionIgnoreReadOnly = 0x10;
        public const int FileDispositionInfoEx = 21;

        [StructLayout(LayoutKind.Sequential)]
        public struct FileInformation
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint VolumeSerialNumber, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare share, IntPtr securityAttributes,
            FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref uint flags, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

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
