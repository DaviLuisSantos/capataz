using System.Runtime.InteropServices;

namespace Capataz.Desktop;

/// <summary>
/// The native side of a Web UI theme. Colors mirror <c>--bg</c>, <c>--fg</c>, <c>--purple</c> and <c>--bg-2</c>
/// (as a Win32 <c>COLORREF</c> in <c>0x00BBGGRR</c> order for the caption bar) in the Web UI's styles.css.
/// </summary>
internal sealed record DesktopTheme(string Name, Color Background, Color Foreground, Color Accent, int CaptionColor, bool Dark)
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    private static readonly DesktopTheme Dracula = new("dracula", Rgb(0x282a36), Rgb(0xf8f8f2), Rgb(0xbd93f9), 0x002c2221, true);
    private static readonly DesktopTheme Slate = new("slate", Rgb(0x16181d), Rgb(0xeceff4), Rgb(0x9b87f5), 0x00171311, true);
    private static readonly DesktopTheme Light = new("light", Rgb(0xffffff), Rgb(0x181a20), Rgb(0x6d28d9), 0x00f8f5f4, false);

    /// <summary>The theme with that name; slate (the Web UI's default) when the name is missing or unknown.</summary>
    public static DesktopTheme For(string? name) => name switch
    {
        "dracula" => Dracula,
        "light" => Light,
        _ => Slate,
    };

    /// <summary>
    /// Applies the theme's dark/light mode and caption color to a window's title bar. Does nothing where Windows lacks
    /// support.
    /// </summary>
    public static void ApplyTitleBar(nint hwnd, DesktopTheme theme)
    {
        if (hwnd == 0) return;
        var dark = theme.Dark ? 1 : 0;
        var caption = theme.CaptionColor;
        try
        {
            // An unsupported attribute is reported in the HRESULT; older Windows 10 builds use the other number.
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref dark, sizeof(int));

            // Windows 11 only; Windows 10 returns a failure HRESULT, which is ignored.
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private static Color Rgb(int rgb) => Color.FromArgb(unchecked((int)0xff000000) | rgb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
