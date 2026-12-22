using System.Text.Json;

namespace Capataz.Core.Media;

/// <summary>Reads the timeline file a video project writes: fps, width, height and scenes, with times in seconds.</summary>
public static class TimelineFile
{
    public static Timeline Parse(string json)
    {
        var timeline = Read(json);

        var tolerance = 0.5 / timeline.Fps;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var expected = 0.0;
        foreach (var scene in timeline.Scenes)
        {
            CheckId(scene, ids);
            if (scene.Duration <= 0)
                throw new InvalidDataException($"Scene '{scene.Id}' needs a positive duration.");
            if (Math.Abs(scene.Start - expected) > tolerance)
                throw new InvalidDataException(
                    $"Scene '{scene.Id}' leaves a gap or overlaps: it must start where the previous one ends.");
            expected = scene.Start + scene.Duration;
        }

        return timeline;
    }

    /// <summary>
    /// The timeline whose times still have to come from the narration: every scene has anchors and none has a
    /// duration. Null when it is not such a draft.
    /// </summary>
    public static Timeline? ParseDraft(string json)
    {
        var timeline = Read(json);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scene in timeline.Scenes)
            CheckId(scene, ids);

        var timed = timeline.Scenes.Count(s => s.Duration > 0);
        if (timed > 0 && timed < timeline.Scenes.Count)
            throw new InvalidDataException("The timeline mixes scenes with and without times.");

        return timed == 0 && timeline.Scenes.All(s => s.Anchors is { Count: > 0 }) ? timeline : null;
    }

    private static Timeline Read(string json)
    {
        Timeline? timeline;
        try
        {
            timeline = JsonSerializer.Deserialize<Timeline>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid timeline JSON: {ex.Message}", ex);
        }

        if (timeline is null)
            throw new InvalidDataException("The timeline is empty.");
        if (timeline.Fps <= 0 || timeline.Width <= 0 || timeline.Height <= 0)
            throw new InvalidDataException("The timeline needs a positive fps, width and height.");
        if (timeline.Scenes is not { Count: > 0 })
            throw new InvalidDataException("The timeline needs at least one scene.");

        return timeline;
    }

    private static void CheckId(TimelineScene? scene, HashSet<string> ids)
    {
        if (scene is null || string.IsNullOrWhiteSpace(scene.Id))
            throw new InvalidDataException("Every scene needs an id.");
        if (!ids.Add(scene.Id))
            throw new InvalidDataException($"Duplicate scene id '{scene.Id}'.");
    }
}
