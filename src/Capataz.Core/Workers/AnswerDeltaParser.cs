using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>
/// Reads the raw stdout lines of a worker and returns the incremental text of its answer, so a question can be shown
/// while it is written. One instance per run: the codex app-server sends the same message as deltas and again as a
/// completed item, and the second one is dropped when the deltas were already returned.
/// </summary>
public sealed class AnswerDeltaParser
{
    private readonly HashSet<string> _streamedItems = [];
    // Claude with --include-partial-messages: the text comes in chunks and again in the whole message.
    private bool _claudeChunks;
    private bool _claudeBlockOpen;

    /// <summary>The text this line adds to the answer, or null when it carries none.</summary>
    public string? Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        var trimmed = line.AsSpan().TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{')
            return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (Str(root, "method") is { } method)
                return FromAppServer(root, method);

            if (root.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.String)
                return ev.GetString() == "step_update" ? FromAgy(root) : null;

            return Str(root, "type") switch
            {
                // codex exec
                "item.completed" => FromCodexExec(root),
                // claude stream-json
                "assistant" => _claudeChunks ? null : FromClaude(root),
                "stream_event" => FromClaudeChunk(root),
                // dsh and the synthetic line of the ACP worker
                "text" or "agent_message_chunk" => NonEmpty(Str(root, "text")),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string? FromAppServer(JsonElement root, string method)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;

        if (method == "item/agentMessage/delta")
        {
            var delta = NonEmpty(Str(p, "delta"));
            if (delta is not null && Str(p, "itemId") is { } id)
                _streamedItems.Add(id);
            return delta;
        }

        if (method == "item/completed" && p.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object
            && Str(item, "type") == "agentMessage")
        {
            if (Str(item, "id") is { } id && _streamedItems.Contains(id))
                return null;
            return NonEmpty(Str(item, "text"));
        }

        return null;
    }

    private static string? FromCodexExec(JsonElement root) =>
        root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object && Str(item, "type") == "agent_message"
            ? NonEmpty(Str(item, "text"))
            : null;

    private static string? FromClaude(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;

        System.Text.StringBuilder? sb = null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object && Str(block, "type") == "text" && Str(block, "text") is { Length: > 0 } text)
                (sb ??= new()).Append(text);
        }
        return sb?.ToString();
    }

    private string? FromClaudeChunk(JsonElement root)
    {
        // A chunk of a subagent is not part of the answer.
        if (root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String)
            return null;
        if (!root.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object)
            return null;
        var type = Str(ev, "type");
        if (type == "content_block_start")
        {
            if (!ev.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object
                || Str(block, "type") != "text")
                return null;
            // A second text block starts on its own paragraph, as it reads once the answer is whole.
            var separator = _claudeBlockOpen ? "\n\n" : null;
            _claudeChunks = _claudeBlockOpen = true;
            return separator;
        }
        if (type != "content_block_delta" || !ev.TryGetProperty("delta", out var delta)
            || delta.ValueKind != JsonValueKind.Object || Str(delta, "type") != "text_delta")
            return null;
        _claudeChunks = _claudeBlockOpen = true;
        return NonEmpty(Str(delta, "text"));
    }

    private static string? FromAgy(JsonElement root) =>
        root.TryGetProperty("step_update", out var step) && step.ValueKind == JsonValueKind.Object
            && Str(step, "step_type") == "agent_response"
            ? NonEmpty(Str(step, "text_delta"))
            : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
