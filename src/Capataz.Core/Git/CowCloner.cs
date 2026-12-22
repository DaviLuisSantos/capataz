using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Capataz.Core.Git;

/// <summary>Result of carrying one directory into a worktree. Method is "clone", "copy" or "mixed".</summary>
public sealed record DirectoryCloneStats(
    string Directory,
    string Method,
    int Files,
    int ClonedFiles,
    long Bytes,
    long DurationMs,
    int SkippedLinks = 0);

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

    public static DirectoryCloneStats CloneDirectory(string source, string destination, string label, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var root = new DirectoryInfo(source);
        if (IsLink(root))
            return new DirectoryCloneStats(label, "copy", 0, 0, 0, Elapsed(clock, started), 1);

        var ctx = new Context(CanTryClone(source, destination));
        CloneTree(root, destination, ctx);
        CopyPending(ctx);

        var method = ctx.Cloned == 0 ? "copy" : ctx.Cloned == ctx.Files ? "clone" : "mixed";
        return new DirectoryCloneStats(label, method, ctx.Files, ctx.Cloned, ctx.Bytes, Elapsed(clock, started), ctx.Skipped);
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

    private sealed class Context(bool tryClone)
    {
        public bool TryClone = tryClone;
        public int Files;
        public int Cloned;
        public long Bytes;
        public int Skipped;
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
        Directory.CreateDirectory(dst);
        foreach (var entry in src.EnumerateFileSystemInfos())
        {
            if (IsLink(entry))
            {
                ctx.Skipped++;
                continue;
            }
            var target = Path.Combine(dst, entry.Name);
            if (entry is DirectoryInfo dir)
            {
                CloneTree(dir, target, ctx);
                continue;
            }

            var file = (FileInfo)entry;
            ctx.Files++;
            ctx.Bytes += file.Length;
            if (ctx.TryClone)
            {
                if (TryCloneFile(file.FullName, target, file.Length))
                {
                    ctx.Cloned++;
                    continue;
                }
                // A failed clone means this filesystem will not do it: stop trying for the rest of the tree.
                ctx.TryClone = false;
            }
            ctx.Pending.Add((file.FullName, target));
        }
    }

    private static bool IsLink(FileSystemInfo info) =>
        info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);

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

    private static string? FileSystemName(string root)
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
