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
                case "step_start":
                    _step = (_step ?? 0) + 1;
                    return null;
                case "tool_use" when root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object:
                    return FromOpenCodePart(part);
                case "tool_call" when GetString(root, "tool") is { Length: > 0 } tool:
                    root.TryGetProperty("input", out var input);
                    return new WorkerActivity(
                        _step,
                        tool,
                        GetString(input, "file_path") ?? GetString(input, "pattern") ?? FirstLine(GetString(input, "command")),
                        GetString(input, "path"),
                        GetString(input, "description"),
                        Fingerprint(input),
                        GetString(root, "kind"));
                case "item.started" when root.TryGetProperty("item", out var codexItem):
                    return FromCodexItem(codexItem, "command_execution", "file_change");
                case "assistant":
                    return FromClaudeAssistant(root);
                default:
                    break;
            }

            if (GetString(root, "event") == "step_update" && root.TryGetProperty("step_update", out var update))
                return FromAgyStep(update);
            if (GetString(root, "method") == "item/started"
                && root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("item", out var appItem))
                return FromCodexItem(appItem, "commandExecution", "fileChange");
            return null;
        }
    }

    private WorkerActivity? FromOpenCodePart(JsonElement part)
    {
        if (GetString(part, "tool") is not { Length: > 0 } tool)
            return null;
        JsonElement input = default;
        if (part.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
            state.TryGetProperty("input", out input);
        var pattern = GetString(input, "pattern");
        var path = GetString(input, "path");
        var target = GetString(input, "filePath")
            ?? GetString(input, "file_path")
            ?? pattern
            ?? path
            ?? FirstLine(GetString(input, "command"));
        var scope = pattern is not null ? path : null;
        return new WorkerActivity(_step, tool, target, scope, GetString(input, "description"), Fingerprint(input));
    }

    private WorkerActivity? FromCodexItem(JsonElement item, string commandType, string fileType)
    {
        var type = GetString(item, "type");
        if (type == commandType)
            return new WorkerActivity(_step, "command_execution", FirstLine(GetString(item, "command")), null, null);
        if (type == fileType)
        {
            string? path = null;
            if (item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
                foreach (var change in changes.EnumerateArray())
                {
                    path = GetString(change, "path");
                    break;
                }
            return new WorkerActivity(_step, "file_change", path, null, null,
                item.TryGetProperty("changes", out var all) ? Fingerprint(all) : null);
        }
        return null;
    }

    private WorkerActivity? FromClaudeAssistant(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var block in content.EnumerateArray())
        {
            if (GetString(block, "type") != "tool_use" || GetString(block, "name") is not { Length: > 0 } name)
                continue;
            block.TryGetProperty("input", out var input);
            return new WorkerActivity(
                _step,
                name,
                GetString(input, "file_path") ?? GetString(input, "pattern") ?? FirstLine(GetString(input, "command")),
                GetString(input, "path"),
                GetString(input, "description"),
                Fingerprint(input));
        }
        return null;
    }

    private WorkerActivity? FromAgyStep(JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object
            || GetString(update, "state") != "ACTIVE" || GetString(update, "step_type") != "tool"
            || GetString(update, "tool_name") is not { Length: > 0 } tool)
            return null;
        JsonElement parameters = default;
        if (update.TryGetProperty("tool_info", out var info) && info.ValueKind == JsonValueKind.Object)
            info.TryGetProperty("parameters", out parameters);
        var hasIndex = update.TryGetProperty("step_index", out var si) && si.ValueKind == JsonValueKind.Number && si.TryGetInt32(out _);
        var step = hasIndex ? si.GetInt32() : _step;
        var target = GetString(parameters, "Path") ?? GetString(parameters, "path") ?? GetString(parameters, "file_path")
            ?? FirstLine(GetString(parameters, "CommandLine") ?? GetString(parameters, "command"));
        // The same step is reported ACTIVE many times while it runs: only a change of step (or of tool and target) counts.
        if (hasIndex)
        {
            if (_lastAgyIndex == step) return null;
            _lastAgyIndex = step;
        }
        else
        {
            if (_lastAgyTool == tool && _lastAgyTarget == target) return null;
            _lastAgyTool = tool;
            _lastAgyTarget = target;
        }
        return new WorkerActivity(step, tool, target, null, GetString(parameters, "description"), Fingerprint(parameters));
    }

    private int? _lastAgyIndex;
    private string? _lastAgyTool, _lastAgyTarget;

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

    /// <summary>A short hash of a tool input; null when there is none.</summary>
    internal static string? Fingerprint(JsonElement input)
    {
        if (input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input.GetRawText()));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
