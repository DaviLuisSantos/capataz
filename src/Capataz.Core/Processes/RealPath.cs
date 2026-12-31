using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Capataz.Core.Processes;

/// <summary>
/// Resolves the path the operating system actually uses for an existing directory.
/// </summary>
/// <remarks>
/// On Windows a process inside an MSIX package (for example one started from a packaged desktop app)
/// sees <c>%LOCALAPPDATA%</c> silently redirected to <c>Packages\&lt;family&gt;\LocalCache\Local</c>.
/// Sandboxed workers such as Codex then see two paths for one folder and refuse to run there
/// (<c>CreateProcessWithLogonW failed: 267</c>). Handing them the final path avoids that; it also
/// resolves junctions and symbolic links.
/// </remarks>
public static class RealPath
{
    public static string Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows() || !Directory.Exists(full))
            return full;
        return TryGetFinalPath(full) ?? full;
    }

    /// <summary>The same for an existing file: a package may redirect a file of a folder it does not redirect.</summary>
    public static string ResolveFile(string path)
    {
        var full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() && File.Exists(full) ? TryGetFinalPath(full) ?? full : full;
    }

    private static string? TryGetFinalPath(string path)
    {
        using var handle = CreateFileW(
            path,
            0, // no access needed to query the name
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics, // required to open a directory
            IntPtr.Zero);
        if (handle.IsInvalid)
            return null;

        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, FileNameNormalized);
            if (length == 0)
                return null;
            if (length < buffer.Length)
                return StripPrefix(new string(buffer, 0, (int)length));
            buffer = new char[length + 1];
        }
    }

    private static string StripPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private const uint FileShareRead = 1, FileShareWrite = 2, FileShareDelete = 4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileNameNormalized = 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);
}
