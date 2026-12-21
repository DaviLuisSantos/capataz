using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Capataz.Cli;

/// <summary>Tells whether a process was started, directly or not, by another one.</summary>
public static class ProcessAncestry
{
    private const int MaxDepth = 64;

    public static bool DescendsFrom(int pid, int ancestor, Func<int, int?>? parentOf = null)
    {
        parentOf ??= ParentOf;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (parentOf(pid) is not { } parent || parent <= 0 || parent == pid)
                return false;
            if (parent == ancestor)
                return true;
            pid = parent;
        }
        return false;
    }

    /// <summary>The parent of <paramref name="pid"/>; null when it cannot be read (gone, no access, unsupported system).</summary>
    public static int? ParentOf(int pid)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.GetProcessById(pid);
                var info = default(BasicInformation);
                return NtQueryInformationProcess(process.SafeHandle, 0, ref info, Marshal.SizeOf<BasicInformation>(), out _) == 0
                    ? (int)info.InheritedFromUniqueProcessId
                    : null;
            }
            if (OperatingSystem.IsLinux())
            {
                // "pid (comm) state ppid ...": comm may hold spaces and parentheses.
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                return int.Parse(fields[1], CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or FormatException)
        {
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        SafeHandle process, int informationClass, ref BasicInformation information, int length, out int returnLength);
}
