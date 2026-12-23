using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Capataz.Core.Git;

/// <summary>
/// Result of carrying one directory into a worktree. Method is "clone", "copy", "mixed" or "link". UnchangedFiles counts,
/// among Files, the ones the worktree already had from an earlier run and that were left alone. Linked counts the packages
/// reached through a junction instead of copied (<see cref="DirectoryLinks"/>).
/// </summary>
public sealed record DirectoryCloneStats(
    string Directory,
    string Method,
    int Files,
    int ClonedFiles,
    long Bytes,
    long DurationMs,
    int SkippedLinks = 0,
    int UnchangedFiles = 0,
    int Linked = 0);

/// <summary>
/// Copies a directory tree with copy-on-write cloning when the filesystem supports it (block clone on ReFS /
/// Windows Dev Drive through FSCTL_DUPLICATE_EXTENTS_TO_FILE, reflink on Linux through FICLONE) and falls back to a
/// regular copy otherwise. Symlinks and junctions are never followed: they are skipped.
/// </summary>
public static class CowCloner
{
    private const uint FsctlDuplicateExtentsToFile = 0x00098344;
    private const ulong Ficlone = 0x40049409;
    private const long MaxChunk = 1L << 30;

    /// <summary>Test hook: when true every file is copied byte by byte and no clone is attempted.</summary>
    public static bool ForceCopy { get; set; }

    /// <summary>
    /// Carries <paramref name="source"/> to <paramref name="destination"/>. With <paramref name="mirror"/>, whatever the
    /// destination has and the source does not is deleted first.
    /// </summary>
    public static DirectoryCloneStats CloneDirectory(
        string source, string destination, string label, TimeProvider? time = null, bool mirror = false)
    {
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var root = new DirectoryInfo(source);
        if (IsLink(root))
            return new DirectoryCloneStats(label, "copy", 0, 0, 0, Elapsed(clock, started), 1);

        // Never written through: a link here would take the copy into someone else's folder.
        var existing = new DirectoryInfo(destination);
        if (existing.Exists && IsLink(existing) && existing.LinkTarget is not null)
            existing.Delete();

        var ctx = new Context(CanTryClone(source, destination), mirror);
        CloneTree(root, destination, ctx);
        CopyPending(ctx);

        var method = ctx.Cloned == 0 ? "copy" : ctx.Cloned == ctx.Files - ctx.Unchanged ? "clone" : "mixed";
        return new DirectoryCloneStats(
            label, method, ctx.Files, ctx.Cloned, ctx.Bytes, Elapsed(clock, started), ctx.Skipped, ctx.Unchanged);
    }

    /// <summary>
    /// True when a clone is worth trying: same volume and ReFS on Windows (NTFS cannot clone); on Linux the
    /// filesystem is only known to support it by trying, so the first failure turns it off.
    /// </summary>
    public static bool CanTryClone(string source, string destination)
    {
        if (ForceCopy)
            return false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var srcRoot = Path.GetPathRoot(Path.GetFullPath(source));
                var dstRoot = Path.GetPathRoot(Path.GetFullPath(destination));
                if (srcRoot is null || !string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                    return false;
                return string.Equals(FileSystemName(srcRoot), "ReFS", StringComparison.OrdinalIgnoreCase);
            }
            return OperatingSystem.IsLinux();
        }
        catch
        {
            return false;
        }
    }

    private sealed class Context(bool tryClone, bool mirror)
    {
        public readonly bool Mirror = mirror;
        public bool TryClone = tryClone;
        public int Files;
        public int Cloned;
        public long Bytes;
        public int Skipped;
        public int Unchanged;
        public readonly List<(string Source, string Target)> Pending = [];
    }

    /// <summary>
    /// Copies the files no clone took, several at a time: a dependency folder is thousands of small files, and one by
    /// one the copy is what a new worktree waits for. Every directory already exists when this runs.
    /// </summary>
    private static void CopyPending(Context ctx)
    {
        if (ctx.Pending.Count == 0)
            return;
        try
        {
            Parallel.ForEach(
                ctx.Pending,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                file => File.Copy(file.Source, file.Target, overwrite: true));
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
        {
            // Callers handle the copy's own exception (IOException, UnauthorizedAccessException), as before.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
        }
    }

    private static void CloneTree(DirectoryInfo src, string dst, Context ctx)
    {
        var existing = ExistingEntries(dst);
        if (existing is null)
            Directory.CreateDirectory(dst);
        var entries = src.GetFileSystemInfos();
        if (ctx.Mirror && existing is not null)
            DeleteExtras(entries, existing);
        foreach (var entry in entries)
        {
            if (IsLink(entry))
            {
                ctx.Skipped++;
                continue;
            }
            var target = Path.Combine(dst, entry.Name);
            if (entry is DirectoryInfo dir)
            {
                if (existing?.GetValueOrDefault(entry.Name) is DirectoryInfo old && IsLink(old) && old.LinkTarget is not null)
                    old.Delete();
                CloneTree(dir, target, ctx);
                continue;
            }

            var file = (FileInfo)entry;
            ctx.Files++;
            ctx.Bytes += file.Length;
            if (existing?.GetValueOrDefault(entry.Name) is FileInfo current)
            {
                if (IsUnchanged(file, current))
                {
                    ctx.Unchanged++;
                    continue;
                }
                // Not overwritten in place: it may be a link, or a hard link to a package manager's global store (pnpm).
                current.Delete();
            }
            if (ctx.TryClone)
            {
                if (TryCloneFile(file.FullName, target, file.Length))
                {
                    // A copy keeps the write time, a clone does not; it is what tells the file apart next time.
                    File.SetLastWriteTimeUtc(target, file.LastWriteTimeUtc);
                    ctx.Cloned++;
                    continue;
                }
                // A failed clone means this filesystem will not do it: stop trying for the rest of the tree.
                ctx.TryClone = false;
            }
            ctx.Pending.Add((file.FullName, target));
        }
    }

    /// <summary>
    /// Same size and write time as the source, which both a copy and a clone leave there: a verification worktree is reused and keeps its
    /// dependency folders, so most files are already there.
    /// </summary>
    private static bool IsUnchanged(FileInfo source, FileInfo existing) =>
        !IsLink(existing) && existing.Length == source.Length && existing.LastWriteTimeUtc == source.LastWriteTimeUtc;

    /// <summary>What <paramref name="directory"/> already has, by name; null when it does not exist.</summary>
    private static Dictionary<string, FileSystemInfo>? ExistingEntries(string directory)
    {
        var info = new DirectoryInfo(directory);
        return info.Exists
            ? info.EnumerateFileSystemInfos().ToDictionary(
                e => e.Name, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
    }

    /// <summary>Deletes links, entries the source lacks, and files where it has a folder (or the reverse).</summary>
    private static void DeleteExtras(FileSystemInfo[] source, Dictionary<string, FileSystemInfo> existing)
    {
        var wanted = source.Where(e => !IsLink(e)).ToDictionary(e => e.Name, existing.Comparer);
        foreach (var (name, entry) in existing.ToArray())
        {
            if (!IsLink(entry) && wanted.TryGetValue(name, out var original) && original is DirectoryInfo == entry is DirectoryInfo)
                continue;
            if (entry is DirectoryInfo directory)
            {
                if (!IsLink(entry))
                    DirectoryLinks.RemoveLinksUnder(directory.FullName);
                directory.Delete(recursive: !IsLink(entry));
            }
            else
                entry.Delete();
            existing.Remove(name);
        }
    }

    /// <summary>Attributes come with the listing; <c>LinkTarget</c> would open every file.</summary>
    internal static bool IsLink(FileSystemInfo info) => info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool TryCloneFile(string src, string dst, long length)
    {
        try
        {
            if (OperatingSystem.IsWindows() && WindowsClone(src, dst, length))
                return true;
            if (OperatingSystem.IsLinux() && LinuxClone(src, dst))
                return true;
        }
        catch
        {
            // Any failure falls back to a normal copy.
        }
        TryDelete(dst);
        return false;
    }

    private static bool LinuxClone(string src, string dst)
    {
        using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        var rc = LinuxNative.ioctl(
            (int)output.SafeFileHandle.DangerousGetHandle(), Ficlone, (int)input.SafeFileHandle.DangerousGetHandle());
        return rc == 0;
    }

    private static bool WindowsClone(string src, string dst, long length)
    {
        var cluster = ClusterSize(dst);
        if (cluster <= 0)
            return false;

        using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(dst, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        if (length == 0)
            return true;
        output.SetLength(length);

        var chunk = MaxChunk / cluster * cluster;
        long offset = 0;
        while (offset < length)
        {
            var remaining = length - offset;
            // The last piece is rounded up to a cluster boundary, as the ioctl requires.
            var count = remaining >= chunk ? chunk : (remaining + cluster - 1) / cluster * cluster;
            var data = new DuplicateExtentsData
            {
                FileHandle = input.SafeFileHandle.DangerousGetHandle(),
                SourceFileOffset = offset,
                TargetFileOffset = offset,
                ByteCount = count,
            };
            if (!WindowsNative.DeviceIoControl(output.SafeFileHandle, FsctlDuplicateExtentsToFile, ref data,
                    Marshal.SizeOf<DuplicateExtentsData>(), IntPtr.Zero, 0, out _, IntPtr.Zero))
                return false;
            offset += count;
        }
        return true;
    }

    private static int ClusterSize(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return root is not null && WindowsNative.GetDiskFreeSpaceW(root, out var spc, out var bps, out _, out _)
            ? (int)(spc * bps)
            : 0;
    }

    internal static string? FileSystemName(string root)
    {
        var name = new StringBuilder(64);
        return WindowsNative.GetVolumeInformationW(root, null, 0, out _, out _, out _, name, name.Capacity)
            ? name.ToString()
            : null;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    private static long Elapsed(TimeProvider clock, long started) =>
        (long)clock.GetElapsedTime(started).TotalMilliseconds;

    [StructLayout(LayoutKind.Sequential)]
    private struct DuplicateExtentsData
    {
        public IntPtr FileHandle;
        public long SourceFileOffset;
        public long TargetFileOffset;
        public long ByteCount;
    }

    private static class WindowsNative
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref DuplicateExtentsData inBuffer,
            int inSize, IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
            out uint freeClusters, out uint totalClusters);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeInformationW(string root, StringBuilder? volumeName, int volumeNameSize,
            out uint serial, out uint maxComponent, out uint flags, StringBuilder fsName, int fsNameSize);
    }

    private static class LinuxNative
    {
        [DllImport("libc", SetLastError = true)]
        public static extern int ioctl(int fd, ulong request, int arg);
    }
}
