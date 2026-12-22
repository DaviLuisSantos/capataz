namespace Capataz.Core;

/// <summary>The media tools and the limits used to inspect rendered files.</summary>
public sealed class MediaOptions
{
    /// <summary>The ffmpeg program; a bare name is looked up on PATH.</summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>The ffprobe program; a bare name is looked up on PATH.</summary>
    public string FfprobePath { get; set; } = "ffprobe";

    /// <summary>Longest frozen picture accepted, in seconds.</summary>
    public double MaxFreezeSeconds { get; set; } = 3;

    /// <summary>Longest black picture accepted, in seconds.</summary>
    public double MaxBlackSeconds { get; set; } = 1;

    /// <summary>Expected loudness of the audio, in LUFS.</summary>
    public double LoudnessTargetLufs { get; set; } = -16;
}
