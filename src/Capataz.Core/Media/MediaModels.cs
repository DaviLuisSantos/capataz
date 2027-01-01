using System.Globalization;

namespace Capataz.Core.Media;

/// <summary><paramref name="Anchors"/> are the narration sentences the scene covers: a draft has them and no times.</summary>
public sealed record TimelineScene(string Id, double Start, double Duration, string? Anchor = null,
    IReadOnlyList<string>? Anchors = null);

public sealed record Timeline(double Fps, int Width, int Height, IReadOnlyList<TimelineScene> Scenes)
{
    /// <summary>Where the last scene ends; 0 without scenes.</summary>
    public double DurationSeconds => Scenes.Count == 0 ? 0 : Scenes.Max(s => s.Start + s.Duration);
}

/// <summary><paramref name="Reason"/> is start, middle, end, cut, first, last or, only for a check that measures, between.</summary>
/// <param name="FromCut">For a start or cut frame: the seconds since its scene began, or, when negative, until it ends.</param>
public sealed record FrameSample(int Frame, double Seconds, string SceneId, string Reason, double? FromCut = null)
{
    /// <summary>What the frame is, in words.</summary>
    public string Moment => (Reason, FromCut) switch
    {
        ("first", _) => "entrance, first frame of the video",
        ("last", _) => "last frame of the video",
        ("middle", _) => "middle of the scene",
        ("end", _) => "end of the scene",
        ("shot", _) => "another moment of the scene",
        (_, >= 0) => $"entrance, {Text(FromCut.Value)} s after the {(Seconds - FromCut < 0.002 ? "start" : "cut")}",
        (_, < 0) => $"leaving, {Text(-FromCut.Value)} s before the cut",
        _ => Reason,
    };

    /// <summary>Whether the scene is only coming in: its text may not be complete yet.</summary>
    public bool IsEntrance => Reason is "first" or "start" || FromCut >= 0;

    /// <summary>Taken as the scene goes out: the transition may already be covering it with the next one.</summary>
    public bool IsLeaving => FromCut < 0;

    private static string Text(double seconds) => seconds.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>The frames a stage renders as stills; <paramref name="Width"/> and <paramref name="Height"/> are the composition's.</summary>
public sealed record StageFrames(IReadOnlyList<FrameSample> Samples, int Width, int Height,
    double? Fps = null, int? DurationInFrames = null, string? PropsFile = null);

public sealed record MediaExpectation(double DurationSeconds, int Width, int Height, double Fps, bool HasNarration);
