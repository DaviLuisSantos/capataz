using System.Security;
using Microsoft.Win32;

namespace Capataz.Desktop;

/// <summary>"Iniciar com o Windows": a per-user Run entry that starts this exe in the tray.</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Capataz";

    /// <summary>True when the Run entry exists; false also when the registry cannot be read.</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string { Length: > 0 };
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Writes or removes the Run entry. A registry failure is ignored: <see cref="IsEnabled"/> tells the result.</summary>
    public static void Set(bool enabled)
    {
        try
        {
            if (enabled)
            {
                if (Environment.ProcessPath is not { } exe) return;
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                key.SetValue(ValueName, $"\"{exe}\" --tray", RegistryValueKind.String);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
        }
    }
}
