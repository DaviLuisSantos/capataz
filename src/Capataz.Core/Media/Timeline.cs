using System.Text.Json;

namespace Capataz.Core.Media;

/// <summary>Reads the timeline file a video project writes: fps, width, height and scenes, with times in seconds.</summary>
public static class TimelineFile
{
    public static Timeline Parse(string json)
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

        var tolerance = 0.5 / timeline.Fps;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var expected = 0.0;
        foreach (var scene in timeline.Scenes)
        {
            if (scene is null || string.IsNullOrWhiteSpace(scene.Id))
                throw new InvalidDataException("Every scene needs an id.");
            if (!ids.Add(scene.Id))
                throw new InvalidDataException($"Duplicate scene id '{scene.Id}'.");
            if (scene.Duration <= 0)
                throw new InvalidDataException($"Scene '{scene.Id}' needs a positive duration.");
            if (Math.Abs(scene.Start - expected) > tolerance)
                throw new InvalidDataException(
                    $"Scene '{scene.Id}' leaves a gap or overlaps: it must start where the previous one ends.");
            expected = scene.Start + scene.Duration;
        }

        return timeline;
    }
}
