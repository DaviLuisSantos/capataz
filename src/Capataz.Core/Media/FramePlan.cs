namespace Capataz.Core.Media;

/// <summary>Chooses which frames of a timeline are worth looking at.</summary>
public static class FramePlan
{
    private const double StartOffsetSeconds = 0.3;
    private const double CutOffsetSeconds = 0.2;

    // A scene that lasts longer has more than one shot: its middle alone does not show what it does.
    private const double OneShotSeconds = 4;

    // Most frames a check that only measures draws: in a long film they are farther apart.
    private const int MaxMeasured = 160;

    /// <summary>
    /// Start, middle and end of each scene, two more inside a long one, both sides of each cut, and the first and last frame, in time
    /// order. Above <paramref name="maxStills"/>, cut frames are dropped first, then the two more, then the middle ones.
    /// </summary>
    public static IReadOnlyList<FrameSample> For(Timeline timeline, int maxStills)
    {
        var scenes = timeline.Scenes;
        if (scenes.Count == 0 || maxStills <= 0)
            return [];

        var fps = timeline.Fps;
        var lastFrame = Math.Max(0, ToFrame(timeline.DurationSeconds, fps) - 1);
        var samples = new Dictionary<int, FrameSample>();

        void Add(int frame, TimelineScene scene, string reason)
        {
            frame = Math.Clamp(frame, 0, lastFrame);
            if (!samples.TryGetValue(frame, out var existing) || Rank(reason) > Rank(existing.Reason))
                samples[frame] = new FrameSample(frame, frame / fps, scene.Id, reason, FromCut(frame / fps, scene, reason));
        }

        Add(0, scenes[0], "first");
        Add(lastFrame, scenes[^1], "last");
        for (var i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            var from = ToFrame(scene.Start, fps);
            var to = Math.Max(from, ToFrame(scene.Start + scene.Duration, fps) - 1);
            Add(Math.Min(ToFrame(scene.Start + StartOffsetSeconds, fps), to), scene, "start");
            Add(Math.Min(ToFrame(scene.Start + scene.Duration / 2, fps), to), scene, "middle");
            Add(to, scene, "end");
            if (scene.Duration > OneShotSeconds)
            {
                Add(ToFrame(scene.Start + scene.Duration / 4, fps), scene, "shot");
                Add(ToFrame(scene.Start + scene.Duration * 3 / 4, fps), scene, "shot");
            }

            if (i == 0)
                continue;
            var previous = scenes[i - 1];
            Add(Math.Max(ToFrame(scene.Start - CutOffsetSeconds, fps), ToFrame(previous.Start, fps)), previous, "cut");
            Add(Math.Min(ToFrame(scene.Start + CutOffsetSeconds, fps), to), scene, "cut");
        }

        var result = samples.Values.OrderBy(s => s.Frame).ToList();
        Thin(result, maxStills, s => s.Reason == "cut");
        Thin(result, maxStills, s => s.Reason == "shot");
        Thin(result, maxStills, s => s.Reason == "middle");
        Thin(result, maxStills, s => s.Reason is "start" or "end");
        Thin(result, maxStills, _ => true);
        return result;
    }

    /// <summary>
    /// The samples and one more at each half second of the film: a check that only measures also sees what shows between the
    /// frames worth looking at, where a shot may last one second.
    /// </summary>
    public static IReadOnlyList<FrameSample> Denser(IReadOnlyList<FrameSample> samples)
    {
        if (samples.LastOrDefault(s => s is { Frame: > 0, Seconds: > 0 }) is not { } last)
            return samples;

        var fps = last.Frame / last.Seconds;
        var step = Math.Max(0.5, last.Seconds / Math.Max(1, MaxMeasured - samples.Count));
        var result = samples.ToDictionary(s => s.Frame);
        for (var i = 0; i * step < last.Seconds; i++)
        {
            var frame = ToFrame(i * step, fps);
            result.TryAdd(frame, new FrameSample(frame, frame / fps, samples.Last(s => s.Frame <= frame || s == samples[0]).SceneId, "between"));
        }
        return result.Values.OrderBy(s => s.Frame).ToList();
    }

    /// <summary>
    /// At most <paramref name="count"/> samples for a contact sheet: one per scene while they fit (the middle one, else one that is not
    /// its entrance), then the last frame, which stays on the screen, then the others inside a scene, then cut frames, in time order.
    /// </summary>
    public static IReadOnlyList<FrameSample> Sheet(IReadOnlyList<FrameSample> samples, int count)
    {
        if (count <= 0)
            return [];

        // With more scenes (or pages) than room, the ones shown are spread over the whole piece.
        var perScene = Spread(samples
            .GroupBy(s => s.SceneId)
            .Select(g => g.FirstOrDefault(s => s.Reason == "middle") ?? Center([.. g.Where(s => !s.IsEntrance)]) ?? Center([.. g])!)
            .ToList(), count)
            .ToList();
        if (perScene.Count < count && samples.FirstOrDefault(s => s.Reason == "last") is { } last && !perScene.Contains(last))
            perScene.Add(last);
        foreach (var reason in new[] { "shot", "cut" })
            perScene.AddRange(Spread(samples.Where(s => s.Reason == reason && !perScene.Contains(s)).ToList(), count - perScene.Count).ToList());
        return perScene.OrderBy(s => s.Frame).ToList();
    }

    private static FrameSample? Center(IReadOnlyList<FrameSample> samples) => samples.Count == 0 ? null : samples[samples.Count / 2];

    private static double? FromCut(double seconds, TimelineScene scene, string reason) => reason switch
    {
        "start" => seconds - scene.Start,
        "cut" when seconds - scene.Start < scene.Duration / 2 => seconds - scene.Start,
        "cut" => seconds - scene.Start - scene.Duration,
        _ => null,
    };

    private static int ToFrame(double seconds, double fps) => (int)Math.Round(seconds * fps, MidpointRounding.AwayFromZero);

    private static int Rank(string reason) => reason switch
    {
        "first" or "last" => 3,
        "start" or "end" => 2,
        "middle" => 1,
        _ => 0,
    };

    // Drops the excess among the matching samples, keeping the survivors spread over the video.
    private static void Thin(List<FrameSample> samples, int max, Func<FrameSample, bool> match)
    {
        var excess = samples.Count - max;
        if (excess <= 0)
            return;

        var candidates = samples.Where(match).ToList();
        var kept = Spread(candidates, candidates.Count - excess).ToHashSet();
        samples.RemoveAll(s => match(s) && !kept.Contains(s));
    }

    private static IEnumerable<FrameSample> Spread(List<FrameSample> items, int count)
    {
        if (count >= items.Count)
            return items;
        return Enumerable.Range(0, Math.Max(0, count))
            .Select(i => items[(int)((i + 0.5) * items.Count / count)]);
    }
}
