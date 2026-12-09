using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>What the stream-json of <c>agy</c> says about a whole run.</summary>
public sealed record AntigravityRun(string? FinalText, TokenUsage? Tokens, string? Status, string? ConversationId, int Turns);

/// <summary>
/// Reads the stream-json of <c>agy</c> (init, step_update and result events). Its input_tokens leaves the cache reads
/// out, so they are added back to the input and also reported as cached.
/// </summary>
public static class AntigravityStream
{
    /// <summary>Whether the line is an event of the stream (init, step_update or result).</summary>
    public static bool IsStreamJson(string line)
    {
        var text = line?.TrimStart();
        if (string.IsNullOrEmpty(text) || text[0] != '{' || !text.Contains("\"event\"", StringComparison.Ordinal))
            return false;
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("event", out var kind)
                && kind.ValueKind == JsonValueKind.String
                && kind.GetString() is "init" or "step_update" or "result";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The result event gives the final text, status and the tokens of the run; without it (a run cut short) the
    /// tokens are the sum of the steps and the final text is null.
    /// </summary>
    public static AntigravityRun Parse(IEnumerable<string> lines)
    {
        string? text = null, status = null, conversation = null;
        TokenUsage? steps = null, total = null;
        var turns = 0;

        foreach (var line in lines)
        {
            if (!IsStreamJson(line))
                continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                var kind = root.GetProperty("event").GetString();
                if (kind == "init")
                {
                    conversation ??= Str(root, "conversation_id");
                    continue;
                }

                if (!root.TryGetProperty(kind!, out var body) || body.ValueKind != JsonValueKind.Object)
                    continue;
                conversation ??= Str(body, "conversation_id");
                var usage = body.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
                    ? ReadUsage(u) : null;

                if (kind == "result")
                {
                    text = Str(body, "response") ?? text;
                    status = Str(body, "status") ?? status;
                    if (body.TryGetProperty("num_turns", out var n) && n.ValueKind == JsonValueKind.Number
                        && n.TryGetInt32(out var count))
                        turns = count;
                    if (usage is not null) total = usage;
                }
                else if (usage is not null)
                {
                    steps = steps?.Add(usage) ?? usage;
                }
            }
            catch (JsonException)
            {
            }
        }

        return new AntigravityRun(text, total ?? steps, status, conversation, turns);
    }

    private static string? Str(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static TokenUsage ReadUsage(JsonElement usage)
    {
        long Count(string property) =>
            usage.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out var number) ? number : 0;

        var cached = Count("cache_read_tokens");
        var written = Count("cache_write_tokens");
        if (written == 0) written = Count("cache_creation_tokens");
        return new TokenUsage(Count("input_tokens") + cached, cached, written, Count("output_tokens"), Count("thinking_tokens"));
    }
}
