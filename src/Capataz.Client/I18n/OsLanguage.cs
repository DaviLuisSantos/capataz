using System.Runtime.InteropServices;

namespace Capataz.Client.I18n;

/// <summary>The language tag of the operating system, read without <c>CultureInfo</c> (InvariantGlobalization).</summary>
internal static class OsLanguage
{
    // LOCALE_NAME_MAX_LENGTH.
    private const int MaxLength = 85;

    /// <summary>Such as <c>pt-BR</c> on Windows or <c>pt_BR.UTF-8</c> elsewhere; null when the system says nothing.</summary>
    public static string? Current()
    {
        if (OperatingSystem.IsWindows())
        {
            var buffer = new char[MaxLength];
            // The length counts the terminating null; 0 is a failure.
            var length = GetUserDefaultLocaleName(buffer, buffer.Length);
            return length > 1 ? new string(buffer, 0, length - 1) : null;
        }

        foreach (var variable in (string[])["LC_ALL", "LC_MESSAGES", "LANG"])
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value)
                return value;
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetUserDefaultLocaleName([Out] char[] localeName, int count);
}
