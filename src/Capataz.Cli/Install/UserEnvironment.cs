using System.Security;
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
}

/// <summary>Real implementation: HKCU registry and Start Menu on Windows, a symlink on Linux.</summary>
public sealed class UserEnvironment : IUserEnvironment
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
