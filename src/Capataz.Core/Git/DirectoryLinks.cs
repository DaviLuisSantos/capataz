using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Capataz.Core.Git;

/// <summary>
/// Gives a worktree the packages of a dependency folder of the repository without copying them: the folder is a real one and
/// each package in it is a junction to the repository's. The folder as a whole is never a link, so a command that empties or
/// rewrites it stays in the worktree. Nothing here deletes or writes through a link.
/// </summary>
public static class DirectoryLinks
{
    /// <summary>Tool caches: written to while running, so they are neither linked nor carried over.</summary>
    private static readonly string[] Caches = [".cache", ".vite"];

    /// <summary>
    /// Fills <paramref name="destination"/> (absent or empty) with a junction for each package and <c>@scope/package</c> of
    /// <paramref name="source"/>, and a copy of its files and dot folders; entries that are links are left out. False, with
    /// nothing left behind, when it cannot be done (not Windows, not NTFS, a network drive, a pnpm layout, a junction that
    /// fails): the caller copies.
    /// </summary>
    public static bool TryLinkPackages(string source, string destination, out int linked)
    {
        linked = 0;
        var from = new DirectoryInfo(Path.GetFullPath(source));
        var to = new DirectoryInfo(Path.GetFullPath(destination));
        if (!CanLink(from, to))
            return false;
        try
        {
            to.Create();
            linked = LinkEntries(from, to.FullName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            linked = 0;
            // Removes the junctions already made before anything else.
            WorktreeManager.DeleteDirectoryAsync(to.FullName).GetAwaiter().GetResult();
            return false;
        }
    }

    /// <summary>Removes the directory links below <paramref name="path"/>, never what they point to. A link itself is left alone.</summary>
    public static void RemoveLinksUnder(string path)
    {
        var root = new DirectoryInfo(path);
        if (!root.Exists || CowCloner.IsLink(root))
            return;
        foreach (var link in LinksIn(root).ToList())
            Directory.Delete(link.FullName, recursive: false);
    }

    /// <summary>True when <paramref name="path"/> is a junction or directory symlink, or holds one at any depth.</summary>
    public static bool ContainsLinks(string path)
    {
        var root = new DirectoryInfo(path);
        if (!root.Exists)
            return false;
        return CowCloner.IsLink(root) ? root.LinkTarget is not null : LinksIn(root).Any();
    }

    /// <summary>
    /// Replaces each link of <paramref name="destination"/> (itself included) that points into <paramref name="source"/> with
    /// a copy of what it points to, so that what is written there afterwards stays there. Other links are left as they are.
    /// </summary>
    public static void Materialize(string source, string destination)
    {
        var from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var root = new DirectoryInfo(Path.GetFullPath(destination));
        if (!root.Exists)
            return;
        List<DirectoryInfo> links = CowCloner.IsLink(root) ? [root] : [.. LinksIn(root)];
        foreach (var link in links)
        {
            if (TargetOf(link) is not { } target || !IsWithin(target, from))
                continue;
            link.Delete();
            if (Directory.Exists(target))
                CowCloner.CloneDirectory(target, link.FullName, link.Name);
        }
    }

    /// <summary>
    /// The folder the packages of <paramref name="destination"/> were linked from: told by the first of its links that leaves
    /// <paramref name="worktree"/>. Null when there is none.
    /// </summary>
    internal static string? LinkedSource(string destination, string worktree)
    {
        var root = new DirectoryInfo(Path.GetFullPath(destination));
        if (!root.Exists || CowCloner.IsLink(root))
            return null;
        var inside = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree));
        foreach (var link in LinksIn(root))
        {
            if (TargetOf(link) is not { } target || IsWithin(target, inside))
                continue;
            var relative = Path.DirectorySeparatorChar + Path.GetRelativePath(root.FullName, link.FullName);
            if (target.EndsWith(relative, PathComparison))
                return target[..^relative.Length];
        }
        return null;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsWithin(string path, string folder) =>
        path.Equals(folder, PathComparison) || path.StartsWith(folder + Path.DirectorySeparatorChar, PathComparison);

    private static string? TargetOf(DirectoryInfo link)
    {
        if (link.LinkTarget is not { } target)
            return null;
        if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\\?\", StringComparison.Ordinal))
            target = target[4..];
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(target, Path.GetDirectoryName(link.FullName)!));
    }

    /// <summary>The directory links below <paramref name="root"/>; no link is ever entered.</summary>
    private static IEnumerable<DirectoryInfo> LinksIn(DirectoryInfo root)
    {
        var pending = new Stack<DirectoryInfo>([root]);
        while (pending.TryPop(out var directory))
        {
            // The overload without options lists hidden and system folders too.
            foreach (var child in directory.EnumerateDirectories())
            {
                if (!CowCloner.IsLink(child))
                    pending.Push(child);
                else if (child.LinkTarget is not null)
                    yield return child;
            }
        }
    }

    private static bool CanLink(DirectoryInfo source, DirectoryInfo destination)
    {
        if (!OperatingSystem.IsWindows() || !source.Exists || CowCloner.IsLink(source)
            || Directory.Exists(Path.Combine(source.FullName, ".pnpm")))
            return false;
        if (File.Exists(destination.FullName)
            || (destination.Exists && (CowCloner.IsLink(destination) || destination.EnumerateFileSystemInfos().Any())))
            return false;
        // A junction may lead to another volume of the same computer: worktrees live beside the data of Capataz, often not on
        // the drive of the repository.
        return IsLocalNtfs(source.FullName) && IsLocalNtfs(destination.FullName);
    }

    private static bool IsLocalNtfs(string path) =>
        Path.GetPathRoot(path) is { } root && !root.StartsWith(@"\\", StringComparison.Ordinal)
        && new DriveInfo(root).DriveType == DriveType.Fixed
        && string.Equals(CowCloner.FileSystemName(root), "NTFS", StringComparison.OrdinalIgnoreCase);

    private static int LinkEntries(DirectoryInfo source, string destination)
    {
        var linked = 0;
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            if (CowCloner.IsLink(entry))
                continue;
            var target = Path.Combine(destination, entry.Name);
            if (entry is not DirectoryInfo directory)
            {
                File.Copy(entry.FullName, target);
            }
            else if (entry.Name.StartsWith('.'))
            {
                if (!Caches.Contains(entry.Name, StringComparer.OrdinalIgnoreCase))
                    CowCloner.CloneDirectory(directory.FullName, target, entry.Name);
            }
            else if (entry.Name.StartsWith('@'))
            {
                Directory.CreateDirectory(target);
                linked += LinkEntries(directory, target);
            }
            else
            {
                CreateJunction(target, directory.FullName);
                linked++;
            }
        }
        return linked;
    }

    /// <summary>
    /// A mount point made by <c>FSCTL_SET_REPARSE_POINT</c> on an empty folder: no child process, and unlike a symlink it
    /// needs no privilege.
    /// </summary>
    private static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        using var handle = Native.CreateFileW(
            link.StartsWith(@"\\", StringComparison.Ordinal) ? link : @"\\?\" + link,
            Native.GenericWrite, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            Native.BackupSemantics | Native.OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw Failure(link);

        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        // REPARSE_DATA_BUFFER: tag, data length, reserved, four name offsets and lengths, then both names, each null-ended.
        var dataLength = 8 + substitute.Length + 2 + print.Length + 2;
        var buffer = new byte[8 + dataLength];
        BitConverter.GetBytes(Native.MountPointTag).CopyTo(buffer, 0);
        BitConverter.GetBytes(checked((ushort)dataLength)).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(buffer, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(buffer, 12);
        BitConverter.GetBytes((ushort)print.Length).CopyTo(buffer, 14);
        substitute.CopyTo(buffer, 16);
        print.CopyTo(buffer, 16 + substitute.Length + 2);

        if (!Native.DeviceIoControl(handle, Native.SetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw Failure(link);
    }

    private static IOException Failure(string link)
    {
        var error = Marshal.GetLastWin32Error();
        return new IOException($"Could not create the junction '{link}': {new Win32Exception(error).Message}");
    }

    private static class Native
    {
        public const uint GenericWrite = 0x40000000, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        public const uint SetReparsePoint = 0x000900A4, MountPointTag = 0xA0000003;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare share, IntPtr securityAttributes,
            FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] inBuffer, int inSize,
            IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);
    }
}
