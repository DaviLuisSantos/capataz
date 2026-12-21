using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Capataz.Cli.Install;

/// <summary>What an installation leaves in the user's profile; each Remove returns true when something was removed.</summary>
public interface IUserEnvironment
{
    /// <summary>Removes only the exact entry <paramref name="installDir"/> from the user's PATH.</summary>
    bool RemoveFromPath(string installDir);

    /// <summary>Removes the "Installed apps" (Uninstall) key.</summary>
    bool RemoveUninstallEntry();

    /// <summary>Removes the Start Menu shortcut.</summary>
    bool RemoveShortcut();

    /// <summary>Removes the desktop's "start with Windows" Run entry.</summary>
    bool RemoveRunEntry();

    /// <summary>Removes the <c>~/.local/bin/capataz</c> link when it points into <paramref name="installDir"/> (Linux).</summary>
    bool RemoveLink(string installDir);

    /// <summary>Removes the <c>Capataz</c> scheduled task that starts the server at logon.</summary>
    bool RemoveScheduledTask();
}

/// <summary>Real implementation: HKCU registry and Start Menu on Windows, a symlink on Linux.</summary>
public sealed partial class UserEnvironment : IUserEnvironment
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Capataz"; // same as Capataz.Desktop.StartupRegistration

    /// <summary>Drops the exact <paramref name="dir"/> entry (case-insensitive, trailing slash ignored); null when absent.</summary>
    public static string? RemovePathEntry(string path, string dir)
    {
        var target = Normalize(dir);
        var parts = path.Split(';');
        var kept = parts.Where(p => !string.Equals(Normalize(p), target, StringComparison.OrdinalIgnoreCase)).ToArray();
        return kept.Length == parts.Length ? null : string.Join(';', kept);
    }

    private static string Normalize(string p) => p.Trim().TrimEnd('\\', '/');

    /// <summary>
    /// PATH with the <paramref name="from"/> entry replaced by <paramref name="to"/> in the same place (or just dropped when
    /// <paramref name="to"/> is already there); null when <paramref name="from"/> is absent.
    /// </summary>
    public static string? MovePathEntry(string path, string from, string to)
    {
        bool Is(string p, string dir) => string.Equals(Normalize(p), Normalize(dir), StringComparison.OrdinalIgnoreCase);
        var parts = path.Split(';');
        if (!parts.Any(p => Is(p, from))) return null;
        var hasTo = parts.Any(p => Is(p, to));
        var moved = new List<string>();
        foreach (var p in parts)
        {
            if (!Is(p, from)) moved.Add(p);
            else if (!hasTo) { moved.Add(to); hasTo = true; }
        }
        return string.Join(';', moved);
    }

    [GeneratedRegex("""(?:"(?<p>[^"]*[\\/]capataz-desktop\.exe)")|(?<p>[^\s"]*[\\/]capataz-desktop\.exe)(?=\s|$)""", RegexOptions.IgnoreCase)]
    private static partial Regex DesktopExe();

    /// <summary>
    /// The "start with Windows" command rewritten to run <paramref name="exe"/> where it ran another
    /// <c>capataz-desktop.exe</c>; null when it runs no desktop exe or already runs <paramref name="exe"/>.
    /// </summary>
    public static string? RetargetRunCommand(string command, string exe)
    {
        var match = DesktopExe().Match(command);
        if (!match.Success || string.Equals(Normalize(match.Groups["p"].Value), Normalize(exe), StringComparison.OrdinalIgnoreCase))
            return null;
        return command[..match.Index] + $"\"{exe}\"" + command[(match.Index + match.Length)..];
    }

    /// <summary>The folder older installs used, before the install folder (<c>%LOCALAPPDATA%\Capataz\bin</c>).</summary>
    public static string LegacyInstallDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Capataz", "bin");

    /// <summary>
    /// Moves what an older install left in the user's profile to <paramref name="installDir"/>: the PATH entry of
    /// <see cref="LegacyInstallDirectory"/> and a "start with Windows" entry that runs another <c>capataz-desktop.exe</c>.
    /// Only when <paramref name="exe"/> (the running binary) is in <paramref name="installDir"/>, so a build run from a
    /// checkout never takes them. Returns what was changed; best effort.
    /// </summary>
    public static IReadOnlyList<string> SyncToInstallDir(string? exe, string? installDir)
    {
        var changed = new List<string>();
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(exe) || string.IsNullOrWhiteSpace(installDir)
            || !string.Equals(Normalize(Path.GetDirectoryName(exe) ?? ""), Normalize(installDir), StringComparison.OrdinalIgnoreCase))
            return changed;
        try
        {
            using (var env = Registry.CurrentUser.OpenSubKey("Environment", writable: true))
            {
                if (env?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string path
                    && MovePathEntry(path, LegacyInstallDirectory(), installDir) is { } updated)
                {
                    env.SetValue("Path", updated, RegistryValueKind.ExpandString);
                    BroadcastEnvironmentChange();
                    changed.Add("PATH");
                }
            }
            var desktop = Path.Combine(installDir, "capataz-desktop.exe");
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (File.Exists(desktop) && run?.GetValue(RunValue) is string command
                && RetargetRunCommand(command, desktop) is { } retargeted)
            {
                run.SetValue(RunValue, retargeted, RegistryValueKind.String);
                changed.Add("Run");
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        return changed;
    }

#pragma warning disable SYSLIB1054 // LibraryImport needs unsafe code in this project, for one call.
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint hWnd, uint msg, nint wParam, string lParam, uint flags, uint timeout, out nint result);
#pragma warning restore SYSLIB1054

    /// <summary>Tells Explorer the environment changed, so terminals opened from now on see the new PATH.</summary>
    private static void BroadcastEnvironmentChange()
    {
        const nint Broadcast = 0xffff;
        const uint SettingChange = 0x001A, AbortIfHung = 0x0002;
        try { SendMessageTimeout(Broadcast, SettingChange, 0, "Environment", AbortIfHung, 2000, out _); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public bool RemoveScheduledTask() => StartupTask.Delete();

    /// <summary>
    /// Keeps the version shown in "Installed apps" in step with an update, when the Uninstall key that install.ps1 wrote
    /// is there and points at <paramref name="installDir"/>. Best effort: false when nothing was changed.
    /// </summary>
    public static bool SetDisplayVersion(string installDir, string version)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(version)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
            if (key?.GetValue("InstallLocation") is not string location
                || !string.Equals(Normalize(location), Normalize(installDir), StringComparison.OrdinalIgnoreCase))
                return false;
            key.SetValue("DisplayVersion", version, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public bool RemoveFromPath(string installDir)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string path) return false;
            if (RemovePathEntry(path, installDir) is not { } updated) return false;
            key.SetValue("Path", updated, RegistryValueKind.ExpandString);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public bool RemoveUninstallEntry()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (key is null) return false;
            key.Close();
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public bool RemoveShortcut()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Capataz.lnk");
            if (!File.Exists(lnk)) return false;
            File.Delete(lnk);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public bool RemoveRunEntry()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(RunValue) is null) return false;
            key.DeleteValue(RunValue, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public bool RemoveLink(string installDir)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            var link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "capataz");
            var info = new FileInfo(link);
            if (info.LinkTarget is not { } target) return false;
            var full = Path.GetFullPath(target, Path.GetDirectoryName(link)!);
            if (!full.StartsWith(Path.GetFullPath(installDir), StringComparison.Ordinal)) return false;
            info.Delete();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
