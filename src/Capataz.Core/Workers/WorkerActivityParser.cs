using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>Turns the lines of one `dsh --json` run into <see cref="WorkerActivity"/> items, one per tool call.</summary>
public sealed class WorkerActivityParser
{
    private const int MaxCommandLength = 120;

    private int? _step;

    /// <summary>Feeds one stdout line; null for anything that is not a tool call (non-JSON lines included).</summary>
    public WorkerActivity? Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            switch (GetString(root, "type"))
            {
                case "status" when GetString(root, "phase") == "step_start":
                    if (root.TryGetProperty("step", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var step))
                        _step = step;
                    return null;
                case "tool_call" when GetString(root, "tool") is { Length: > 0 } tool:
                    root.TryGetProperty("input", out var input);
                    return new WorkerActivity(
                        _step,
                        tool,
                        GetString(input, "file_path") ?? GetString(input, "pattern") ?? FirstLine(GetString(input, "command")),
                        GetString(input, "path"),
                        GetString(input, "description"));
                default:
                    return null;
            }
        }
    }

    private static string? FirstLine(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        var line = command.TrimStart().Split('\n', 2)[0].TrimEnd();
        if (line.Length <= MaxCommandLength)
            return line;
        // Never cut a surrogate pair in half.
        var length = char.IsHighSurrogate(line[MaxCommandLength - 1]) ? MaxCommandLength - 1 : MaxCommandLength;
        return line[..length];
    }

    private static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
