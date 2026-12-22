using System.Runtime.InteropServices;

namespace Capataz.Core.Orchestration;

/// <summary>Limits the configured concurrency to what the free RAM supports at startup.</summary>
public static class ConcurrencyPlanner
{
    public static int Decide(int configured, bool auto, long? availableBytes, long reserveMb, long perWorkerMb)
        => DecideWithFloor(configured, auto, availableBytes, reserveMb, perWorkerMb, availableBytes);

    // freeBytes is the RAM really free now: what the floor of two workers is decided on.
    private static int DecideWithFloor(int configured, bool auto, long? availableBytes, long reserveMb, long perWorkerMb, long? freeBytes)
    {
        if (!auto || availableBytes is null)
            return Math.Max(1, configured);

        var availableMb = availableBytes.Value / (1024 * 1024);
        var fit = (availableMb - reserveMb) / Math.Max(1, perWorkerMb);
        // With at least the reserve really free, two workers are allowed (up to configured) even if RAM does not cover them.
        var floor = (freeBytes ?? 0) / (1024 * 1024) >= reserveMb ? Math.Min(configured, 2) : 1;
        return (int)Math.Max(1, Math.Min(configured, Math.Max(floor, fit)));
    }

    /// <summary>
    /// Same as <see cref="Decide"/> for a running instance: the RAM the active workers already occupy counts as
    /// available, so they do not lower the limit by themselves.
    /// </summary>
    public static int DecideRunning(int configured, bool auto, long? availableBytes, long reserveMb, long perWorkerMb, int inUse)
        => DecideWithFloor(configured, auto, availableBytes + inUse * perWorkerMb * 1024 * 1024, reserveMb, perWorkerMb, availableBytes);

    /// <summary>Free physical memory in bytes, or null when it cannot be read on this platform.</summary>
    public static long? AvailableMemoryBytes() => SystemMemoryBytes().AvailableBytes;

    /// <summary>Total and free physical memory in bytes, or null when unreadable on this platform.</summary>
    public static (long? TotalBytes, long? AvailableBytes) SystemMemoryBytes()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                return GlobalMemoryStatusEx(ref status)
                    ? ((long)status.ullTotalPhys, (long)status.ullAvailPhys)
                    : (null, null);
            }

            if (OperatingSystem.IsLinux())
            {
                long? total = null;
                long? available = null;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                        total = ParseMemInfoKb(line) * 1024;
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        available = ParseMemInfoKb(line) * 1024;
                    if (total is not null && available is not null)
                        break;
                }
                return (total, available);
            }
        }
        catch
        {
            // Unreadable: the caller falls back to the configured value.
        }

        return (null, null);
    }

    private static long? ParseMemInfoKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out var kb) ? kb : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
