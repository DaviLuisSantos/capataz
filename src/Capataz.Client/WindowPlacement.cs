using System.Text.Json;

namespace Capataz.Client;

/// <summary>The usable area of a monitor, in virtual screen coordinates.</summary>
public readonly record struct ScreenArea(int X, int Y, int Width, int Height);

/// <summary>Where the desktop window was left: bounds, maximized state and zoom factor, kept in window.json.</summary>
public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized, double Zoom)
{
    public const int MinWidth = 640;
    public const int MinHeight = 420;
    public const double MinZoom = 0.25;
    public const double MaxZoom = 4;

    /// <summary>Height of the strip at the top of the window that the user drags it by.</summary>
    private const int TitleHeight = 32;

    /// <summary>How much of that strip must be on a monitor, in each direction, for the position to be kept.</summary>
    private const int MinVisibleWidth = 100;
    private const int MinVisibleHeight = 16;

    /// <summary>
    /// The saved placement, with the zoom clamped. Null when the file is missing, unreadable, not valid JSON or has no
    /// positive size.
    /// </summary>
    public static WindowPlacement? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var placement = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(path));
            if (placement is null || placement.Width <= 0 || placement.Height <= 0) return null;
            return placement with { Zoom = ClampZoom(placement.Zoom) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the placement, creating the folder. I/O errors reach the caller.</summary>
    public void Save(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        File.WriteAllText(path, JsonSerializer.Serialize(this with { Zoom = ClampZoom(Zoom) }));
    }

    /// <summary>
    /// This placement adjusted to the monitors present (the first one is the primary). The position is kept while
    /// enough of the title bar is on some monitor; otherwise the window is centered on the primary one. The size is
    /// limited to that monitor, but never below <see cref="MinWidth"/> x <see cref="MinHeight"/>.
    /// </summary>
    public WindowPlacement Fit(IReadOnlyList<ScreenArea> screens)
    {
        var width = Math.Max(Width, MinWidth);
        var height = Math.Max(Height, MinHeight);
        var fitted = this with { Width = width, Height = height, Zoom = ClampZoom(Zoom) };
        if (screens.Count == 0) return fitted;

        ScreenArea? current = null;
        long best = 0;
        foreach (var s in screens)
        {
            var visibleWidth = Overlap(X, width, s.X, s.Width);
            var visibleHeight = Overlap(Y, TitleHeight, s.Y, s.Height);
            if (visibleWidth < MinVisibleWidth || visibleHeight < MinVisibleHeight) continue;
            if (visibleWidth * visibleHeight <= best) continue;
            best = visibleWidth * visibleHeight;
            current = s;
        }

        var screen = current ?? screens[0];
        var w = Math.Max(Math.Min(width, screen.Width), MinWidth);
        var h = Math.Max(Math.Min(height, screen.Height), MinHeight);

        // A shrunk dimension is repositioned too: the old origin could leave the smaller window off the monitor.
        var x = current is not null && w == width ? X : screen.X + Math.Max(0, (screen.Width - w) / 2);
        var y = current is not null && h == height ? Y : screen.Y + Math.Max(0, (screen.Height - h) / 2);

        return fitted with { X = x, Y = y, Width = w, Height = h };
    }

    /// <summary>Length shared by two segments (long: a hand-edited file may hold values that overflow int).</summary>
    private static long Overlap(int start, int length, int otherStart, int otherLength) =>
        Math.Max(0, Math.Min((long)start + length, (long)otherStart + otherLength) - Math.Max(start, otherStart));

    private static double ClampZoom(double zoom) => double.IsNaN(zoom) ? 1 : Math.Clamp(zoom, MinZoom, MaxZoom);
}
