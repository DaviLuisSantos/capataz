using System.Runtime.InteropServices;

namespace Capataz.Core.Orchestration;

/// <summary>Limits the configured concurrency to what the free RAM supports at startup.</summary>
public static class ConcurrencyPlanner
{
    public static int Decide(int configured, bool auto, long? availableBytes, long reserveMb, long perWorkerMb)
    {
        if (!auto || availableBytes is null)
            return Math.Max(1, configured);

        var availableMb = availableBytes.Value / (1024 * 1024);
        var fit = (availableMb - reserveMb) / Math.Max(1, perWorkerMb);
        return (int)Math.Max(1, Math.Min(configured, fit));
    }

    /// <summary>
    /// Same as <see cref="Decide"/> for a running instance: the RAM the active workers already occupy counts as
    /// available, so they do not lower the limit by themselves.
    /// </summary>
    public static int DecideRunning(int configured, bool auto, long? availableBytes, long reserveMb, long perWorkerMb, int inUse)
        => Decide(configured, auto, availableBytes + inUse * perWorkerMb * 1024 * 1024, reserveMb, perWorkerMb);

    /// <summary>Free physical memory in bytes, or null when it cannot be read on this platform.</summary>
    public static long? AvailableMemoryBytes()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                return GlobalMemoryStatusEx(ref status) ? (long)status.ullAvailPhys : null;
            }

            if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (!line.StartsWith("MemAvailable:", StringComparison.Ordinal)) continue;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], out var kb)) return kb * 1024;
                }
            }
        }
        catch
        {
            // Unreadable: the caller falls back to the configured value.
        }

        return null;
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
