namespace Capataz.Core.Media;

/// <summary><paramref name="Anchors"/> are the narration sentences the scene covers: a draft has them and no times.</summary>
public sealed record TimelineScene(string Id, double Start, double Duration, string? Anchor = null,
    IReadOnlyList<string>? Anchors = null);

public sealed record Timeline(double Fps, int Width, int Height, IReadOnlyList<TimelineScene> Scenes)
{
    /// <summary>Where the last scene ends; 0 without scenes.</summary>
    public double DurationSeconds => Scenes.Count == 0 ? 0 : Scenes.Max(s => s.Start + s.Duration);
}

/// <summary><paramref name="Reason"/> is start, middle, end, cut, first or last.</summary>
public sealed record FrameSample(int Frame, double Seconds, string SceneId, string Reason);

/// <summary>The frames a stage renders as stills; <paramref name="Width"/> and <paramref name="Height"/> are the composition's.</summary>
public sealed record StageFrames(IReadOnlyList<FrameSample> Samples, int Width, int Height);

public sealed record MediaExpectation(double DurationSeconds, int Width, int Height, double Fps, bool HasNarration);
