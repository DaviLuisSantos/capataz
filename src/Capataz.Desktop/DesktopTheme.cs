using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Capataz.Desktop;

/// <summary>
/// The native side of a Web UI theme. Colors mirror <c>--bg</c>, <c>--fg</c>, <c>--run</c> and <c>--bg-2</c>
/// (as a Win32 <c>COLORREF</c> in <c>0x00BBGGRR</c> order for the caption bar) of the Web UI's theme.ts. The icon colors
/// arrive already resolved by the Web UI (it decides whether the icon follows the theme); the brand colors are the fallback.
/// </summary>
internal sealed record DesktopTheme(string Name, Color Background, Color Foreground, Color Accent, int CaptionColor, bool Dark,
    Color IconGround, Color IconFigure)
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    private static readonly DesktopTheme Prumo = Preset("prumo", 0x15181b, 0xeceef0, 0x78b6ff, 0x0f1113, true);
    private static readonly DesktopTheme Cal = Preset("cal", 0xffffff, 0x14181b, 0x1a5fbe, 0xedeeee, false);
    private static readonly DesktopTheme Planta = Preset("planta", 0x10263d, 0xe8f1fa, 0x8cc8ff, 0x0c1b2c, true);
    private static readonly DesktopTheme Slate = Preset("slate", 0x16181d, 0xeceff4, 0x67d4ef, 0x101115, true);
    private static readonly DesktopTheme Dracula = Preset("dracula", 0x282a36, 0xf8f8f2, 0x8be9fd, 0x1d1e27, true);

    /// <summary>The theme with that name; Prumo (the Web UI's default) when the name is missing or unknown.</summary>
    public static DesktopTheme For(string? name) => name switch
    {
        "cal" or "light" => Cal,
        "planta" => Planta,
        "slate" => Slate,
        "dracula" => Dracula,
        _ => Prumo,
    };

    /// <summary>
    /// The theme described by a Web UI <c>theme</c> message. Each color and <c>dark</c> is read on its own: a field that
    /// is missing or invalid keeps the value of the theme named by <c>value</c>.
    /// </summary>
    public static DesktopTheme FromMessage(JsonElement message)
    {
        var theme = For(Text("value"));
        return theme with
        {
            Background = ParseColor(Text("background")) ?? theme.Background,
            Foreground = ParseColor(Text("foreground")) ?? theme.Foreground,
            Accent = ParseColor(Text("accent")) ?? theme.Accent,
            CaptionColor = ParseColor(Text("caption")) is { } caption ? ToColorRef(caption) : theme.CaptionColor,
            IconGround = ParseColor(Text("iconGround")) ?? theme.IconGround,
            IconFigure = ParseColor(Text("iconFigure")) ?? theme.IconFigure,
            Dark = message.TryGetProperty("dark", out var dark) && dark.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? dark.GetBoolean()
                : theme.Dark,
        };

        string? Text(string name) =>
            message.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    /// <summary>An opaque color from <c>#rrggbb</c>, or null when the text has any other form.</summary>
    public static Color? ParseColor(string? text) =>
        text is ['#', _, _, _, _, _, _]
        && int.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)
            ? Rgb(rgb)
            : null;

    /// <summary>The color as a Win32 <c>COLORREF</c> (<c>0x00BBGGRR</c>).</summary>
    public static int ToColorRef(Color color) => color.R | color.G << 8 | color.B << 16;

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

    private static DesktopTheme Preset(string name, int background, int foreground, int accent, int caption, bool dark) =>
        new(name, Rgb(background), Rgb(foreground), Rgb(accent), ToColorRef(Rgb(caption)), dark, Rgb(0x15181b), Rgb(0xf5b83d));

    private static Color Rgb(int rgb) => Color.FromArgb(unchecked((int)0xff000000) | rgb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
