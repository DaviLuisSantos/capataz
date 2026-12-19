using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Capataz.Client;

namespace Capataz.Desktop;

/// <summary>
/// Icons drawn in code (no image assets): the brand icon in the theme's colors, plus a status dot in the bottom-right
/// corner for the tray state, or a badge counting what needs you. Icons are cached per color pair and shared, so callers
/// must not dispose them; when the theme colors change, the generation before the previous one is disposed (the caller
/// has assigned the new icons by then). UI thread only.
/// </summary>
internal static class TrayIcons
{
    /// <summary>Badge value drawn as "9+".</summary>
    private const int BadgeOverflow = 10;

    /// <summary>Sizes from this one up use the full art; below it, the small art made for 16 to 32 px.</summary>
    private const int FullArtFrom = 48;

    private static readonly int[] WindowSizes = [16, 20, 24, 32, 48, 256];

    /// <summary>Icons of one pair of theme colors.</summary>
    private sealed class Generation(Color ground, Color figure)
    {
        public readonly Color Ground = ground;
        public readonly Color Figure = figure;
        public readonly Dictionary<(TrayStatus Status, int Badge, int Size), Icon> Tray = [];
        public Icon? Window;

        public void Dispose()
        {
            foreach (var icon in Tray.Values) icon.Dispose();
            Window?.Dispose();
        }
    }

    private static Generation? _current;
    private static Generation? _previous;

    /// <summary>5x7 pixel glyphs of the badge digits 1-9, one string per row.</summary>
    private static readonly string[][] Digits =
    [
        ["..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."],
        [".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####"],
        ["####.", "....#", "....#", ".###.", "....#", "....#", "####."],
        ["...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#."],
        ["#####", "#....", "####.", "....#", "....#", "#...#", ".###."],
        [".###.", "#....", "#....", "####.", "#...#", "#...#", ".###."],
        ["#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."],
        [".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."],
        [".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."],
    ];

    private static readonly string[] Plus = ["...", "...", ".#.", "###", ".#.", "...", "..."];

    /// <summary>The tray icon at the current small icon size; a badge (1-9, "9+") when <paramref name="needsYou"/> &gt; 0.</summary>
    public static Icon For(TrayStatus status, int needsYou, DesktopTheme theme)
    {
        var generation = GenerationFor(theme);
        var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        var key = (status, Math.Clamp(needsYou, 0, BadgeOverflow), size);
        if (!generation.Tray.TryGetValue(key, out var icon))
            generation.Tray[key] = icon = Build([size], generation, status, key.Item2, size);
        return icon;
    }

    /// <summary>The window icon (no status dot): one image per size, so title bar, taskbar and Alt+Tab each get a sharp one.</summary>
    public static Icon Window(DesktopTheme theme)
    {
        var generation = GenerationFor(theme);
        return generation.Window ??= Build(WindowSizes, generation, TrayStatus.Idle, 0, SystemInformation.IconSize.Width, dot: false);
    }

    private static Generation GenerationFor(DesktopTheme theme)
    {
        if (_current is { } c && c.Ground == theme.IconGround && c.Figure == theme.IconFigure) return c;
        _previous?.Dispose();
        _previous = _current;
        return _current = new Generation(theme.IconGround, theme.IconFigure);
    }

    private static Color ColorFor(TrayStatus status) => status switch
    {
        TrayStatus.NeedsYou => Color.FromArgb(230, 140, 20),  // amber: plan ready, failure, partial delivery
        TrayStatus.Running => Color.FromArgb(40, 120, 220),   // blue: something is running
        TrayStatus.Done => Color.FromArgb(40, 160, 80),       // green: finished since you last looked
        TrayStatus.Offline => Color.FromArgb(170, 60, 60),    // dull red: server down
        _ => Color.FromArgb(110, 110, 120),                   // gray: idle
    };

    /// <summary>Builds an .ico in memory. The returned icon owns its data and handle.</summary>
    private static Icon Build(int[] sizes, Generation colors, TrayStatus status, int badge, int preferredSize, bool dot = true)
    {
        var images = sizes.Select(size =>
        {
            using var bmp = Draw(colors, size, dot ? status : TrayStatus.Idle, badge);
            return size >= 256 ? ToPng(bmp) : ToDib(bmp);
        }).ToArray();

        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((ushort)0);
            w.Write((ushort)1); // type: icon
            w.Write((ushort)sizes.Length);
            var offset = 6 + 16 * sizes.Length;
            for (var i = 0; i < sizes.Length; i++)
            {
                var dimension = (byte)(sizes[i] >= 256 ? 0 : sizes[i]); // 0 means 256
                w.Write(dimension);
                w.Write(dimension);
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((ushort)1);
                w.Write((ushort)32);
                w.Write(images[i].Length);
                w.Write(offset);
                offset += images[i].Length;
            }
            foreach (var image in images) w.Write(image);
        }
        stream.Position = 0;
        return new Icon(stream, preferredSize, preferredSize);
    }

    private static Bitmap Draw(Generation colors, int size, TrayStatus status, int badge)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        BrandMark.Draw(g, new RectangleF(0, 0, size, size), size < FullArtFrom, colors.Ground, colors.Figure);

        if (badge > 0) DrawBadge(g, size, badge);
        else if (status != TrayStatus.Idle) DrawStatusDot(g, size, ColorFor(status));
        return bmp;
    }

    /// <summary>A filled dot in the bottom-right corner, about 35% of the icon, with a thin light ring that separates it from the icon.</summary>
    private static void DrawStatusDot(Graphics g, int size, Color color)
    {
        var ring = Math.Max(1f, size / 16f);
        var diameter = size * 0.35f;
        var outer = diameter + 2 * ring;
        var x = size - outer;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillEllipse(Brushes.White, x, x, outer, outer);
        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, x + ring, x + ring, diameter, diameter);
    }

    /// <summary>A red box in the bottom-right corner with the count in whole pixels (no font smoothing).</summary>
    private static void DrawBadge(Graphics g, int size, int badge)
    {
        var scale = Math.Max(1, size / 12);
        string[][] glyphs = badge >= BadgeOverflow ? [Digits[8], Plus] : [Digits[badge - 1]];
        var columns = glyphs.Sum(glyph => glyph[0].Length) + glyphs.Length - 1; // 1 column between glyphs
        var width = (columns + 2) * scale;
        var height = (7 + 2) * scale;
        var left = size - width;
        var top = size - height;

        g.SmoothingMode = SmoothingMode.None;
        // White edge around the red box: it separates the badge from the icon and from either taskbar theme.
        g.FillRectangle(Brushes.White, left - 1, top - 1, width + 1, height + 1);
        using (var red = new SolidBrush(Color.FromArgb(200, 25, 35)))
            g.FillRectangle(red, left, top, width, height);

        var x = left + scale;
        foreach (var glyph in glyphs)
        {
            for (var row = 0; row < glyph.Length; row++)
                for (var col = 0; col < glyph[row].Length; col++)
                    if (glyph[row][col] == '#')
                        g.FillRectangle(Brushes.White, x + col * scale, top + (row + 1) * scale, scale, scale);
            x += (glyph[0].Length + 1) * scale;
        }
    }

    private static byte[] ToPng(Bitmap bmp)
    {
        using var stream = new MemoryStream();
        bmp.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    /// <summary>The icon flavor of a 32-bit DIB: header with doubled height, bottom-up BGRA rows, empty AND mask.</summary>
    private static byte[] ToDib(Bitmap bmp)
    {
        var size = bmp.Width;
        var maskLength = (size + 31) / 32 * 4 * size;
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(40);       // header size
        w.Write(size);
        w.Write(size * 2); // color rows + mask rows
        w.Write((ushort)1);
        w.Write((ushort)32);
        w.Write(0);        // uncompressed
        w.Write(size * size * 4 + maskLength);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        for (var y = size - 1; y >= 0; y--)
            for (var x = 0; x < size; x++)
                w.Write(bmp.GetPixel(x, y).ToArgb());
        w.Write(new byte[maskLength]); // transparency comes from the alpha channel
        w.Flush();
        return stream.ToArray();
    }
}
