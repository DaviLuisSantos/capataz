using System.Diagnostics;
using System.Runtime.InteropServices;
using Capataz.Client;

namespace Capataz.Desktop;

/// <summary>
/// Progress on the window's taskbar button (ITaskbarList3): indeterminate while running, a full "paused" (orange/
/// yellow) bar when something needs you, nothing otherwise. UI thread only.
/// </summary>
internal static class TaskbarProgress
{
    private static ITaskbarList3? _taskbar;

    public static void Apply(IntPtr hwnd, TrayStatus status)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (_taskbar is null)
            {
                var created = (ITaskbarList3)Activator.CreateInstance(
                    Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), throwOnError: true)!)!;
                created.HrInit();
                _taskbar = created;
            }

            switch (status)
            {
                case TrayStatus.Running:
                    _taskbar.SetProgressState(hwnd, ProgressState.Indeterminate);
                    break;
                case TrayStatus.NeedsYou:
                    _taskbar.SetProgressState(hwnd, ProgressState.Paused);
                    _taskbar.SetProgressValue(hwnd, 1, 1);
                    break;
                default:
                    _taskbar.SetProgressState(hwnd, ProgressState.None);
                    break;
            }
        }
        catch (Exception ex)
        {
            // Cosmetic only: without a taskbar (Explorer restarting, no shell) the app goes on.
            Debug.WriteLine($"Taskbar progress unavailable: {ex.Message}");
        }
    }

    private enum ProgressState
    {
        None = 0,
        Indeterminate = 1,
        Paused = 8,
    }

    /// <summary>Methods in vtable order (ITaskbarList, ITaskbarList2, ITaskbarList3), up to the last one used.</summary>
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, ProgressState state);
    }
}
