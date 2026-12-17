using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Capataz.Core.Api;

namespace Capataz.Core.Processes;

/// <summary>
/// Tracks child processes started by Capataz (workers, leads, ACP pools, app-server) so <c>/health</c>
/// can measure the memory of each spawned process tree and its descendants.
/// </summary>
public static class ActiveProcessRegistry
{
    private static readonly ConcurrentDictionary<int, string> Tracked = new();

    /// <summary>Registers <paramref name="pid"/> until the returned handle is disposed.</summary>
    public static IDisposable Track(int pid, string name)
    {
        Tracked[pid] = string.IsNullOrWhiteSpace(name) ? "worker" : name;
        return new Registration(pid);
    }

    /// <summary>
    /// Measures the private memory (falling back to working set) of every tracked process tree
    /// plus any standalone local <c>ollama</c> model-runner processes.
    /// </summary>
    public static IReadOnlyList<WorkerMemoryInfo> SnapshotMemory()
    {
        var entries = Tracked.ToArray();
        var children = entries.Length > 0 ? BuildChildrenMap() : null;
        var counted = new HashSet<int>();
        var result = new List<WorkerMemoryInfo>();

        foreach (var (rootPid, name) in entries)
        {
            if (!IsAlive(rootPid))
            {
                Tracked.TryRemove(rootPid, out _);
                continue;
            }

            long treeBytes = 0;
            var queue = new Queue<int>();
            if (counted.Add(rootPid))
                queue.Enqueue(rootPid);

            while (queue.Count > 0)
            {
                var pid = queue.Dequeue();
                treeBytes += ReadProcessMemoryBytes(pid);

                if (children is not null && children.TryGetValue(pid, out var list))
                {
                    foreach (var child in list)
                    {
                        if (counted.Add(child))
                            queue.Enqueue(child);
                    }
                }
            }

            if (treeBytes > 0)
                result.Add(new WorkerMemoryInfo(name, rootPid, treeBytes));
        }

        // Local Ollama runs outside Capataz's process tree; include it when present.
        AppendExternalProcesses("ollama", "ollama", counted, result);
        AppendExternalProcesses("ollama_llama_server", "ollama", counted, result);

        return result;
    }

    private static void AppendExternalProcesses(
        string processName,
        string label,
        HashSet<int> counted,
        List<WorkerMemoryInfo> result)
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName(processName))
            {
                using (proc)
                {
                    if (!counted.Add(proc.Id))
                        continue;
                    var bytes = ReadProcessMemoryBytes(proc);
                    if (bytes > 0)
                        result.Add(new WorkerMemoryInfo(label, proc.Id, bytes));
                }
            }
        }
        catch
        {
            // Best effort; ignore if process enumeration fails.
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static long ReadProcessMemoryBytes(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return ReadProcessMemoryBytes(proc);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return 0;
        }
    }

    private static long ReadProcessMemoryBytes(Process proc)
    {
        try
        {
            // PrivateMemorySize64 avoids double-counting shared pages; fall back to WorkingSet64 when 0.
            var bytes = proc.PrivateMemorySize64;
            return bytes > 0 ? bytes : proc.WorkingSet64;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return 0;
        }
    }

    private static Dictionary<int, List<int>> BuildChildrenMap()
    {
        var pairs = OperatingSystem.IsWindows()
            ? ParentsFromSnapshotWindows()
            : OperatingSystem.IsLinux()
                ? ParentsFromProc()
                : [];

        var children = new Dictionary<int, List<int>>();
        foreach (var (pid, ppid) in pairs)
        {
            if (pid == ppid)
                continue;
            if (!children.TryGetValue(ppid, out var list))
                children[ppid] = list = [];
            list.Add(pid);
        }
        return children;
    }

    internal static List<(int Pid, int Ppid)> ParentsFromSnapshotWindows()
    {
        var result = new List<(int, int)>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
            return result;

        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (Process32First(snapshot, ref entry))
            {
                do
                {
                    result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID));
                }
                while (Process32Next(snapshot, ref entry));
            }
        }
        catch
        {
            // Best effort; return whatever was collected.
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return result;
    }

    private static List<(int Pid, int Ppid)> ParentsFromProc()
    {
        var result = new List<(int, int)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                    continue;
                try
                {
                    var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                    var close = stat.LastIndexOf(')');
                    if (close < 0)
                        continue;
                    var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid))
                        result.Add((pid, ppid));
                }
                catch
                {
                    // Process ended while reading.
                }
            }
        }
        catch
        {
            // No /proc available.
        }
        return result;
    }

    private sealed class Registration(int pid) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Tracked.TryRemove(pid, out _);
        }
    }

    private const uint Th32csSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
