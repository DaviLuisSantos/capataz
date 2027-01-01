using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Capataz.Core.Processes;

/// <summary>
/// Asks a child process to stop the way a terminal would: SIGINT on Unix, Ctrl+C on Windows. Gives agent CLIs and
/// test runners the chance to flush logs, write their session and clean up before the caller falls back to a kill.
/// Every failure is swallowed: the caller kills the tree anyway when the process does not exit within its grace.
/// </summary>
public static class ProcessInterrupt
{
    private const int Sigint = 2;
    private const uint CtrlCEvent = 0;
    private const uint AttachParentProcess = unchecked((uint)-1);
    private const uint HandleFlagProtectFromClose = 2;
    private static readonly IntPtr InvalidHandle = new(-1);

    /// <summary>Standard input, output and error.</summary>
    private static readonly int[] StdHandles = [-10, -11, -12];

    /// <summary>How long our own process keeps swallowing Ctrl+C after it generated one (the event reaches us late under load).</summary>
    private const long SwallowMilliseconds = 5000;

    private static readonly object WindowsGate = new();
    private static ConsoleCtrlHandler? _swallow;
    private static long _swallowUntil;

    /// <summary>
    /// Sends the interrupt. True when it was delivered; false when the process already exited or the signal could not
    /// be sent. It does not wait for the process to exit.
    /// </summary>
    public static bool TryInterrupt(Process p)
    {
        try
        {
            if (p.HasExited)
                return false;
            var pid = p.Id;
            return OperatingSystem.IsWindows() ? InterruptWindows(pid) : InterruptUnix(pid);
        }
        catch
        {
            return false;
        }
    }

    // A terminal delivers SIGINT to the whole foreground group. The child is not in a group of its own, so the
    // descendants are signalled one by one: a shell that dies of SIGINT would otherwise orphan the command it was
    // waiting for, and the orphan would keep the output pipes open.
    private static bool InterruptUnix(int pid)
    {
        var descendants = Descendants(pid);
        var sent = kill(pid, Sigint) == 0;
        foreach (var child in descendants)
        {
            try { kill(child, Sigint); }
            catch { /* best effort */ }
        }
        return sent;
    }

    // Ctrl+C can only be generated for the console the caller is attached to: borrow the child's console, ignore the
    // event ourselves, generate it for every process on that console, then give the console back.
    private static bool InterruptWindows(int pid)
    {
        lock (WindowsGate)
        {
            var hadConsole = HasConsole();
            var ignoring = false;
            var sent = false;
            var std = HoldStdHandles();
            try
            {
                FreeConsole();
                if (!AttachConsole((uint)pid))
                    return false;

                // A late delivery can reach us after the ignore flag is cleared: this handler is called first then
                // and keeps the event from stopping our own process.
                if (_swallow is null)
                {
                    _swallow = SwallowRecentInterrupt;
                    SetConsoleCtrlHandler(_swallow, true);
                }
                Interlocked.Exchange(ref _swallowUntil, Environment.TickCount64 + SwallowMilliseconds);

                ignoring = SetConsoleCtrlHandler(null, true);
                sent = GenerateConsoleCtrlEvent(CtrlCEvent, 0);
                if (sent)
                    Thread.Sleep(100); // let the event reach the processes on the console while we still ignore it
                return sent;
            }
            catch
            {
                return sent;
            }
            finally
            {
                try
                {
                    FreeConsole();
                    if (hadConsole)
                        AttachConsole(AttachParentProcess);
                    for (var i = 0; i < std.Length; i++)
                        SetStdHandle(StdHandles[i], std[i]);
                    if (ignoring)
                        SetConsoleCtrlHandler(null, false);
                }
                catch
                {
                    // Nothing else to restore.
                }
            }
        }
    }

    /// <summary>
    /// FreeConsole closes the console handles of this process, but Console.Out keeps writing to the number it read at first,
    /// and Windows gives that number to the next file opened: the console log of a server went into its own database.
    /// A handle protected from closing keeps its number for as long as the process lives.
    /// </summary>
    private static IntPtr[] HoldStdHandles()
    {
        var handles = Array.ConvertAll(StdHandles, GetStdHandle);
        foreach (var handle in handles)
            if (handle != IntPtr.Zero && handle != InvalidHandle)
                SetHandleInformation(handle, HandleFlagProtectFromClose, HandleFlagProtectFromClose);
        return handles;
    }

    private static bool HasConsole()
    {
        try { return GetConsoleWindow() != IntPtr.Zero || GetConsoleCP() != 0; }
        catch { return false; }
    }

    private static bool SwallowRecentInterrupt(uint ctrlType) =>
        ctrlType == CtrlCEvent && Environment.TickCount64 < Interlocked.Read(ref _swallowUntil);

    /// <summary>Every process below <paramref name="root"/>, from a system snapshot on Windows, /proc on Linux and ps elsewhere; empty on failure.</summary>
    internal static List<int> Descendants(int root)
    {
        var parents = OperatingSystem.IsWindows() ? ActiveProcessRegistry.ParentsFromSnapshotWindows()
            : OperatingSystem.IsLinux() ? ParentsFromProc()
            : ParentsFromPs();
        var children = new Dictionary<int, List<int>>();
        foreach (var (pid, ppid) in parents)
        {
            if (!children.TryGetValue(ppid, out var list))
                children[ppid] = list = [];
            list.Add(pid);
        }

        var result = new List<int>();
        var seen = new HashSet<int> { root };
        var queue = new Queue<int>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            if (!children.TryGetValue(queue.Dequeue(), out var list))
                continue;
            foreach (var child in list)
            {
                if (!seen.Add(child))
                    continue;
                result.Add(child);
                queue.Enqueue(child);
            }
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
                    // "pid (comm) state ppid ...": comm may hold spaces and parentheses, so parse after the last ')'.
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
                    // The process ended while we were reading it.
                }
            }
        }
        catch
        {
            // No /proc: no descendants.
        }
        return result;
    }

    private static List<(int Pid, int Ppid)> ParentsFromPs()
    {
        var result = new List<(int, int)>();
        try
        {
            var psi = new ProcessStartInfo("ps")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[] { "-A", "-o", "pid=", "-o", "ppid=" })
                psi.ArgumentList.Add(arg);
            using var ps = Process.Start(psi);
            if (ps is null)
                return result;
            var output = ps.StandardOutput.ReadToEndAsync();
            if (!ps.WaitForExit(2000))
            {
                try { ps.Kill(); } catch { /* ignore */ }
                return result;
            }
            foreach (var line in output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2
                    && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                    && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid))
                    result.Add((pid, ppid));
            }
        }
        catch
        {
            // No ps: no descendants.
        }
        return result;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool ConsoleCtrlHandler(uint ctrlType);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler? handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleCP();
}
