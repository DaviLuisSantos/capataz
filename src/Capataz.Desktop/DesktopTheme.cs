using System.Runtime.InteropServices;

namespace Capataz.Desktop;

/// <summary>
/// The native side of a Web UI theme. Colors mirror <c>--bg</c>, <c>--fg</c> and <c>--purple</c> in the Web UI's
/// styles.css.
/// </summary>
internal sealed record DesktopTheme(string Name, Color Background, Color Foreground, Color Accent, bool Dark)
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

    private static readonly DesktopTheme Dracula = new("dracula", Rgb(0x282a36), Rgb(0xf8f8f2), Rgb(0xbd93f9), true);
    private static readonly DesktopTheme Slate = new("slate", Rgb(0x16181d), Rgb(0xeceff4), Rgb(0x9b87f5), true);
    private static readonly DesktopTheme Light = new("light", Rgb(0xffffff), Rgb(0x181a20), Rgb(0x6d28d9), false);

    /// <summary>The theme with that name; dracula (the Web UI's default) when the name is missing or unknown.</summary>
    public static DesktopTheme For(string? name) => name switch
    {
        "slate" => Slate,
        "light" => Light,
        _ => Dracula,
    };

    /// <summary>Switches a window's title bar between dark and light. Does nothing where Windows lacks support.</summary>
    public static void ApplyTitleBar(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return;
        var value = dark ? 1 : 0;
        try
        {
            // An unsupported attribute is reported in the HRESULT; older Windows 10 builds use the other number.
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private static Color Rgb(int rgb) => Color.FromArgb(unchecked((int)0xff000000) | rgb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
