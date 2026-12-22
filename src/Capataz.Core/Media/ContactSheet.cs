using System.ComponentModel;
using System.Text;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Media;

/// <summary>Puts labeled stills side by side in one image, with ffmpeg.</summary>
public sealed class ContactSheet(ICommandRunner runner, IOptions<CapatazOptions> options)
{
    /// <summary>
    /// Writes <paramref name="output"/> with the images in rows of <paramref name="columns"/>, no side longer than
    /// <paramref name="maxPx"/>. The images must share one size, as the frames of one video do. False when ffmpeg fails.
    /// </summary>
    public async Task<bool> BuildAsync(IReadOnlyList<(string Path, string Label)> images, string output, int columns, int maxPx,
        CancellationToken ct)
    {
        if (images.Count == 0)
            return false;

        columns = Math.Clamp(columns, 1, images.Count);
        var rows = (images.Count + columns - 1) / columns;
        var cell = Math.Max(2, maxPx / Math.Max(columns, rows));
        var font = FontOption();

        List<string> arguments = ["-v", "error", "-hide_banner", "-y"];
        var graph = new StringBuilder();
        for (var i = 0; i < images.Count; i++)
        {
            arguments.AddRange(["-i", Path.GetFullPath(images[i].Path)]);
            graph.Append($"[{i}:v]scale={cell}:{cell}:force_original_aspect_ratio=decrease,pad={cell}:{cell}:(ow-iw)/2:(oh-ih)/2,setsar=1,")
                .Append($"drawtext={font}expansion=none:text='{Clean(images[i].Label)}':x=8:y=8:fontsize={Math.Max(10, cell / 18)}")
                .Append($":fontcolor=white:box=1:boxcolor=black@0.6:boxborderw=4[v{i}];");
        }

        for (var i = 0; i < images.Count; i++)
            graph.Append($"[v{i}]");
        graph.Append($"concat=n={images.Count}:v=1:a=0,tile={columns}x{rows}[sheet]");

        var full = Path.GetFullPath(output);
        var folder = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(folder);
        arguments.AddRange(["-filter_complex", graph.ToString(), "-map", "[sheet]", "-frames:v", "1", full]);

        try
        {
            var result = await runner.RunAsync(options.Value.Media.FfmpegPath, arguments, folder,
                TimeSpan.FromSeconds(options.Value.Checks.StageTimeoutSeconds), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result is { ExitCode: 0, TimedOut: false, Cancelled: false };
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            return false;
        }
    }

    // The label sits inside a filter graph, where escaping has two levels: keep only characters that need none.
    private static string Clean(string label) =>
        string.Concat(label.Select(c => char.IsLetterOrDigit(c) || " .-_#@+/()".Contains(c) ? c : ' '));

    // Windows builds of ffmpeg often have no fontconfig setup, so drawtext needs a font file there.
    private static string FontOption()
    {
        if (!OperatingSystem.IsWindows())
            return "";
        var font = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
        return File.Exists(font) ? $"fontfile='{font.Replace('\\', '/').Replace(":", "\\:")}':" : "";
    }
}
