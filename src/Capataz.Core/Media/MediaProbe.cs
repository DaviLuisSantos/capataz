using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Media;

/// <summary>What ffprobe says a file holds; a zero means it did not say.</summary>
public sealed record MediaStreams(bool HasVideo, bool HasAudio, int Width, int Height, double Fps, double DurationSeconds);

/// <summary>A stretch ffmpeg reported; a null end means it was still going when the file ended.</summary>
public sealed record MediaSegment(double Start, double? End);

public sealed record MediaScan(IReadOnlyList<MediaSegment> Black, IReadOnlyList<MediaSegment> Freeze,
    IReadOnlyList<MediaSegment> Silence, double? IntegratedLufs);

/// <summary>Inspects a rendered file with ffprobe and ffmpeg and says what is wrong with it.</summary>
public sealed partial class MediaProbe(ICommandRunner runner, IOptions<CapatazOptions> options)
{
    private const double SilenceSeconds = 2;
    private const double LoudnessToleranceLu = 3;

    /// <summary>The finding <see cref="LevelAsync"/> settles.</summary>
    internal const string LoudnessRule = "loudness";

    public async Task<IReadOnlyList<CheckFinding>> InspectAsync(string file, MediaExpectation expected, CancellationToken ct)
    {
        var media = options.Value.Media;
        var path = Path.GetFullPath(file);

        var (probe, probeError) = await TryRunAsync(media.FfprobePath,
            ["-v", "error", "-of", "json", "-show_streams", "-show_format", path], path, ct).ConfigureAwait(false);
        if (probe is null)
            return [Unavailable(probeError)];
        if (ParseStreams(probe.StdOut) is not { } streams)
            return [Unavailable("ffprobe wrote no readable JSON")];

        var findings = CheckStreams(streams, expected);
        if (!streams.HasVideo && !streams.HasAudio)
            return findings;

        List<string> arguments = ["-hide_banner", "-nostats", "-i", path];
        // Short minimum for black: a single black frame at the start counts. Tighter than the ffmpeg defaults, which take a
        // title on a dark background (#101418) for black.
        if (streams.HasVideo)
            arguments.AddRange(["-vf", $"{BlackFilter},freezedetect=d={Number(media.MaxFreezeSeconds)}"]);
        if (streams.HasAudio)
            arguments.AddRange(["-af", $"silencedetect=d={Number(SilenceSeconds)},ebur128"]);
        arguments.AddRange(["-f", "null", "-"]);

        var (scan, scanError) = await TryRunAsync(media.FfmpegPath, arguments, path, ct).ConfigureAwait(false);
        if (scan is null)
            findings.Add(Unavailable(scanError));
        else
            findings.AddRange(CheckScan(ParseScan(scan.StdErr), streams, expected, media));
        return findings;
    }

    /// <summary>Reads the output of <c>ffprobe -of json -show_streams -show_format</c>; null when it is not that.</summary>
    public static MediaStreams? ParseStreams(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("streams", out var streams)
                || streams.ValueKind != JsonValueKind.Array)
                return null;

            JsonElement? video = null;
            var hasAudio = false;
            foreach (var stream in streams.EnumerateArray())
            {
                var type = Text(stream, "codec_type");
                if (type == "audio")
                    hasAudio = true;
                else if (type == "video" && video is null && !IsCoverArt(stream))
                    video = stream;
            }

            var duration = root.TryGetProperty("format", out var format) ? Seconds(format, "duration") : 0;
            if (video is not { } picture)
                return new MediaStreams(false, hasAudio, 0, 0, 0, duration);

            // The video stream is exact; the container may be longer by the padding of the audio. WebM only has the latter.
            var own = Seconds(picture, "duration");
            var fps = Rate(Text(picture, "avg_frame_rate"));
            return new MediaStreams(true, hasAudio, Integer(picture, "width"), Integer(picture, "height"),
                fps > 0 ? fps : Rate(Text(picture, "r_frame_rate")), own > 0 ? own : duration);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a copy of the file with the sound at the expected loudness; the picture is not touched. False when there is no sound to
    /// level or ffmpeg could not do it.
    /// </summary>
    public async Task<bool> LevelAsync(string file, string output, CancellationToken ct)
    {
        var media = options.Value.Media;
        var path = Path.GetFullPath(file);
        var (scan, _) = await TryRunAsync(media.FfmpegPath,
            ["-hide_banner", "-nostats", "-i", path, "-vn", "-af", "ebur128", "-f", "null", "-"], path, ct).ConfigureAwait(false);
        // Under the gate of the measurement (-70) there is only silence, and raising it gives noise.
        if (scan is null || ParseScan(scan.StdErr).IntegratedLufs is not { } lufs || lufs is <= -60 or >= 0)
            return false;

        string[] codec = Path.GetExtension(output).Equals(".webm", StringComparison.OrdinalIgnoreCase)
            ? ["-c:a", "libopus", "-b:a", "160k"]
            : ["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"];
        // The limiter keeps the peaks under -1 dB; without level=0 it would raise the sound again.
        var filter = $"volume={Number(media.LoudnessTargetLufs - lufs)}dB,alimiter=limit=0.89:level=0";
        var (done, _) = await TryRunAsync(media.FfmpegPath,
            ["-hide_banner", "-nostats", "-v", "error", "-y", "-i", path, "-map", "0", "-c", "copy", "-af", filter, .. codec, output],
            path, ct).ConfigureAwait(false);
        return done is not null && File.Exists(output);
    }

    /// <summary>Reads what blackdetect, freezedetect, silencedetect and ebur128 logged.</summary>
    public static MediaScan ParseScan(string stderr)
    {
        List<MediaSegment> black = [], freeze = [], silence = [];
        double? frozenSince = null, silentSince = null, lufs = null;
        foreach (var line in stderr.Split('\n'))
        {
            if (BlackLine().Match(line) is { Success: true } b)
                black.Add(new MediaSegment(Value(b, 1), Value(b, 2)));
            else if (FreezeLine().Match(line) is { Success: true } f)
            {
                if (f.Groups[1].Value == "start")
                    frozenSince = Value(f, 2);
                else if (frozenSince is { } start)
                {
                    freeze.Add(new MediaSegment(start, Value(f, 2)));
                    frozenSince = null;
                }
            }
            else if (SilenceLine().Match(line) is { Success: true } s)
            {
                if (s.Groups[1].Value == "start")
                    silentSince = Value(s, 2);
                else if (silentSince is { } start)
                {
                    silence.Add(new MediaSegment(start, Value(s, 2)));
                    silentSince = null;
                }
            }
            // Only the summary starts a line with "I:"; the progress lines of ebur128 carry it in the middle.
            else if (LoudnessLine().Match(line) is { Success: true } l)
                lufs = Value(l, 1);
        }

        if (frozenSince is { } openFreeze)
            freeze.Add(new MediaSegment(openFreeze, null));
        if (silentSince is { } openSilence)
            silence.Add(new MediaSegment(openSilence, null));
        return new MediaScan(black, freeze, silence, lufs);
    }

    private static List<CheckFinding> CheckStreams(MediaStreams streams, MediaExpectation expected)
    {
        List<CheckFinding> findings = [];
        if (!streams.HasVideo)
            findings.Add(Blocking("no_video", "The file has no video stream."));

        var frame = expected.Fps > 0 ? 1 / expected.Fps : 0;
        if (Math.Abs(streams.DurationSeconds - expected.DurationSeconds) > frame + 1e-6)
            findings.Add(Blocking("duration",
                $"The video lasts {Number(streams.DurationSeconds)}s; {Number(expected.DurationSeconds)}s expected."));

        if (streams.HasVideo && (streams.Width != expected.Width || streams.Height != expected.Height))
            findings.Add(Blocking("resolution",
                $"The video is {streams.Width}x{streams.Height}; {expected.Width}x{expected.Height} expected."));
        if (streams.HasVideo && Math.Abs(streams.Fps - expected.Fps) > 0.01)
            findings.Add(Blocking("fps", $"The video has {Number(streams.Fps)} fps; {Number(expected.Fps)} expected."));
        if (expected.HasNarration && !streams.HasAudio)
            findings.Add(Blocking("no_audio", "Narration is expected, but the file has no audio stream."));
        return findings;
    }

    private static IEnumerable<CheckFinding> CheckScan(MediaScan scan, MediaStreams streams, MediaExpectation expected,
        MediaOptions media)
    {
        double Length(MediaSegment segment) => (segment.End ?? streams.DurationSeconds) - segment.Start;
        var halfFrame = expected.Fps > 0 ? 0.5 / expected.Fps : 0.02;

        foreach (var segment in scan.Black)
        {
            if (segment.Start <= halfFrame)
                yield return Blocking("black_start", $"The video starts black, for {Number(Length(segment))}s.", segment.Start);
            else if (Length(segment) > media.MaxBlackSeconds)
                yield return Blocking("black",
                    $"Black picture for {Number(Length(segment))}s (at most {Number(media.MaxBlackSeconds)}s).", segment.Start);
        }

        foreach (var segment in scan.Freeze.Where(s => Length(s) > media.MaxFreezeSeconds))
            yield return Warning("freeze",
                $"Frozen picture for {Number(Length(segment))}s (at most {Number(media.MaxFreezeSeconds)}s).", segment.Start);

        if (expected.HasNarration)
            foreach (var segment in scan.Silence.Where(s => Length(s) > SilenceSeconds))
                yield return Warning("silence", $"Silence for {Number(Length(segment))}s in a narrated video.", segment.Start);

        if (scan.IntegratedLufs is { } lufs && Math.Abs(lufs - media.LoudnessTargetLufs) > LoudnessToleranceLu)
            yield return Warning(LoudnessRule,
                $"Integrated loudness is {Number(lufs)} LUFS; {Number(media.LoudnessTargetLufs)} LUFS expected.");
    }

    private async Task<(CommandResult? Result, string Error)> TryRunAsync(string program, IReadOnlyList<string> arguments,
        string file, CancellationToken ct)
    {
        var name = Path.GetFileNameWithoutExtension(program);
        try
        {
            var result = await runner.RunAsync(program, arguments, Path.GetDirectoryName(file) ?? file,
                TimeSpan.FromSeconds(options.Value.Checks.StageTimeoutSeconds), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.Cancelled)
                throw new OperationCanceledException(ct);
            if (result.TimedOut)
                return (null, $"{name} timed out");
            if (result.ExitCode != 0)
                return (null, $"{name} exited with code {result.ExitCode}: {LastLine(result.StdErr)}");
            return (result, "");
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            return (null, $"{name} could not run: {e.Message}");
        }
    }

    private static CheckFinding Blocking(string rule, string message, double? time = null) =>
        new("blocking", rule, message, TimeSeconds: time);

    private static CheckFinding Warning(string rule, string message, double? time = null) =>
        new("warning", rule, message, TimeSeconds: time);

    private static CheckFinding Unavailable(string reason) =>
        Warning("probe_unavailable", $"The file was not fully inspected: {reason}");

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static double Value(Match match, int group) => Parse(match.Groups[group].Value);

    private static double Parse(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double Seconds(JsonElement element, string name) => Parse(Text(element, name));

    private static int Integer(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static bool IsCoverArt(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition) && Integer(disposition, "attached_pic") == 1;

    // "30000/1001"
    private static double Rate(string? rate)
    {
        var parts = rate?.Split('/') ?? [];
        if (parts.Length != 2)
            return Parse(rate);
        var divisor = Parse(parts[1]);
        return divisor > 0 ? Parse(parts[0]) / divisor : 0;
    }

    internal const string BlackFilter = "blackdetect=d=0.01:pix_th=0.03:pic_th=0.999";

    [GeneratedRegex(@"black_start:\s*(-?[\d.]+)\s+black_end:\s*(-?[\d.]+)")]
    private static partial Regex BlackLine();

    [GeneratedRegex(@"freeze_(start|end):\s*(-?[\d.]+)")]
    private static partial Regex FreezeLine();

    [GeneratedRegex(@"silence_(start|end):\s*(-?[\d.]+)")]
    private static partial Regex SilenceLine();

    [GeneratedRegex(@"^\s*I:\s*(-?[\d.]+)\s+LUFS")]
    private static partial Regex LoudnessLine();
}
