using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Capataz.Client;

namespace Capataz.Desktop;

/// <summary>Icons drawn at startup (no image assets): a "C" on a disc whose color tells the tray state.</summary>
internal static class TrayIcons
{
    private static readonly Dictionary<TrayStatus, Icon> Cache = [];

    public static Icon For(TrayStatus status)
    {
        if (Cache.TryGetValue(status, out var icon)) return icon;
        var color = status switch
        {
            TrayStatus.NeedsYou => Color.FromArgb(230, 140, 20),  // amber: plan ready, failure, partial delivery
            TrayStatus.Running => Color.FromArgb(40, 120, 220),   // blue: something is running
            TrayStatus.Done => Color.FromArgb(40, 160, 80),       // green: finished since you last looked
            TrayStatus.Offline => Color.FromArgb(150, 60, 60),    // dull red: server down
            _ => Color.FromArgb(110, 110, 120),                   // gray: idle
        };
        icon = Draw(color, 32);
        Cache[status] = icon;
        return icon;
    }

    private static Icon Draw(Color color, int size)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, 1, 1, size - 2, size - 2);
            using var font = new Font("Segoe UI", size * 0.5f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("C", font, Brushes.White, new RectangleF(0, 0, size, size), format);
        }
        var handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone(); // the clone owns its own handle
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
