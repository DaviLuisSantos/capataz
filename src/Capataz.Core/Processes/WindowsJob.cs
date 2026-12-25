using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Capataz.Core.Processes;

/// <summary>
/// A Windows Job Object that kills every process in it when it is closed, also when this process dies. It restricts
/// neither files nor the network.
/// </summary>
public sealed class WindowsJob : IDisposable
{
    private const int ExtendedLimitInformationClass = 9;
    private const uint KillOnJobClose = 0x2000;

    private readonly JobHandle _handle;

    private WindowsJob(JobHandle handle) => _handle = handle;

    /// <summary>
    /// Puts a started process in a new job, with what it already started; what it starts from then on belongs to it too. Null outside
    /// Windows, when the process already exited, or when it failed, and then <paramref name="warning"/> says why.
    /// </summary>
    public static WindowsJob? TryAssign(Process process, out string? warning)
    {
        warning = null;
        if (!OperatingSystem.IsWindows())
            return null;

        var handle = CreateJobObjectW(IntPtr.Zero, null);
        var info = new ExtendedLimitInformation { Basic = { LimitFlags = KillOnJobClose } };
        if (!handle.IsInvalid
            && SetInformationJobObject(handle, ExtendedLimitInformationClass, ref info,
                (uint)Marshal.SizeOf<ExtendedLimitInformation>())
            && AssignProcessToJobObject(handle, process.SafeHandle))
        {
            AssignEarlyChildren(handle, process);
            return new WindowsJob(handle);
        }

        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (!process.HasExited)
            warning = $"[capataz] sandbox: the process could not be put in a Job Object (error {error}); "
                + "its child processes may outlive it.";
        return null;
    }

    // A process started without suspending it may have children before it is in the job, and they may have their own: looks
    // again until nothing is left outside.
    private static void AssignEarlyChildren(JobHandle job, Process process)
    {
        for (var pass = 0; pass < 5; pass++)
        {
            var added = false;
            foreach (var child in ProcessRunner.OpenDescendants(process))
            {
                using (child)
                {
                    if (IsProcessInJob(child.SafeHandle, job, out var inside) && !inside)
                        added |= AssignProcessToJobObject(job, child.SafeHandle);
                }
            }
            if (!added)
                return;
        }
    }

    public void Dispose() => _handle.Dispose();

    private sealed class JobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public JobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern JobHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        JobHandle job, int informationClass, ref ExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(JobHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, JobHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
