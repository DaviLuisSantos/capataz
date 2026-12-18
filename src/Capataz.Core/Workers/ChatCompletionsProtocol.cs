using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <param name="Error">An <c>error</c> object that came in the body, even with HTTP 200.</param>
public sealed record ChatCompletion(string? Content, TokenUsage? Tokens, string? Model, string? Error);

/// <summary>The OpenAI <c>chat/completions</c> request and response, shared by every provider that speaks it.</summary>
public static partial class ChatCompletionsProtocol
{
    public const string JsonSchemaMode = "json_schema";
    public const string JsonObjectMode = "json_object";

    /// <summary>
    /// The request body. With a schema, <c>json_schema</c> sends it strict; <c>json_object</c> asks for a JSON object
    /// (the schema then goes in the prompt, see <c>JsonText.WithSchema</c>).
    /// </summary>
    public static string Body(string model, string prompt, string? jsonSchema, string schemaMode)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "user", content = prompt } },
        };

        if (!string.IsNullOrWhiteSpace(jsonSchema))
        {
            if (string.Equals(schemaMode, JsonObjectMode, StringComparison.OrdinalIgnoreCase))
            {
                payload["response_format"] = new { type = "json_object" };
            }
            else
            {
                using var doc = JsonDocument.Parse(jsonSchema);
                payload["response_format"] = new
                {
                    type = "json_schema",
                    json_schema = new { name = "out", strict = true, schema = doc.RootElement.Clone() },
                };
            }
        }

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>The answer of a successful response; throws <see cref="JsonException"/> when the body is not JSON.</summary>
    public static ChatCompletion Parse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new ChatCompletion(null, null, null, "returned non-object JSON");

        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            return new ChatCompletion(null, null, null, GetString(error, "message") ?? "unknown error");

        return new ChatCompletion(ExtractContent(root), ExtractTokens(root), GetString(root, "model")?.Trim(), null);
    }

    /// <summary>The model is missing (404), rate limited (429) or failing (5xx): the next one is worth trying.</summary>
    public static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests || (int)status >= 500;

    public static string Clip(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length > 300 ? t[..300] + "..." : t;
    }

    private static string? ExtractContent(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0
            || choices[0].ValueKind != JsonValueKind.Object
            || !choices[0].TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object)
            return null;

        var content = GetString(message, "content");
        return content is null ? null : ThinkBlock().Replace(content, "").Trim();
    }

    private static TokenUsage? ExtractTokens(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;

        var input = GetLong(usage, "prompt_tokens");
        var output = GetLong(usage, "completion_tokens");
        return input > 0 || output > 0 ? new TokenUsage(input, 0, 0, output, 0) : null;
    }

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? Math.Max(0, n)
            : 0;

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}
