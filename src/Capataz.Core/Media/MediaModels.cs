namespace Capataz.Core.Media;

public sealed record TimelineScene(string Id, double Start, double Duration, string? Anchor = null);

public sealed record Timeline(double Fps, int Width, int Height, IReadOnlyList<TimelineScene> Scenes)
{
    /// <summary>Where the last scene ends; 0 without scenes.</summary>
    public double DurationSeconds => Scenes.Count == 0 ? 0 : Scenes.Max(s => s.Start + s.Duration);
}

/// <summary><paramref name="Reason"/> is start, middle, end, cut, first or last.</summary>
public sealed record FrameSample(int Frame, double Seconds, string SceneId, string Reason);

public sealed record MediaExpectation(double DurationSeconds, int Width, int Height, double Fps, bool HasNarration);
