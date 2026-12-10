using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

public sealed record OllamaResponse(string? Content, TokenUsage? Tokens, long DurationMs, string? Error);

/// <summary>Local Ollama HTTP client used for low-cost single-turn tasks (router, tie judge, critic fallback, memory).</summary>
public interface IOllamaClient
{
    bool IsEnabled { get; }
    string Model { get; }

    Task<OllamaResponse> ChatAsync(
        string prompt,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        bool? think = null);
}

public sealed partial class OllamaClient(
    IOptions<CapatazOptions> options,
    HttpClient? http = null,
    TimeProvider? time = null) : IOllamaClient
{
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public bool IsEnabled => options.Value.Ollama.Enabled;

    public string Model => string.IsNullOrWhiteSpace(options.Value.Ollama.Model)
        ? "qwen3:8b"
        : options.Value.Ollama.Model.Trim();

    public async Task<OllamaResponse> ChatAsync(
        string prompt,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        bool? think = null)
    {
        var started = _time.GetTimestamp();
        var o = options.Value.Ollama;
        if (!o.Enabled)
            return new OllamaResponse(null, null, ElapsedMs(started), "ollama is not enabled");

        var baseUrl = string.IsNullOrWhiteSpace(o.BaseUrl) ? "http://127.0.0.1:11434" : o.BaseUrl.Trim().TrimEnd('/');
        var effectiveModel = string.IsNullOrWhiteSpace(model) ? Model : model.Trim();
        var effectiveTimeout = timeout > TimeSpan.Zero
            ? timeout
            : TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds));

        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["model"] = effectiveModel,
                ["messages"] = new[] { new { role = "user", content = prompt } },
                ["stream"] = false,
                ["think"] = think ?? o.Think,
            };

            if (!string.IsNullOrWhiteSpace(o.KeepAlive))
                payload["keep_alive"] = o.KeepAlive.Trim();

            if (o.NumCtx > 0)
                payload["options"] = new Dictionary<string, object> { ["num_ctx"] = o.NumCtx };

            if (!string.IsNullOrWhiteSpace(jsonSchema))
            {
                using var schemaDoc = JsonDocument.Parse(jsonSchema);
                payload["format"] = schemaDoc.RootElement.Clone();
            }

            var jsonBody = JsonSerializer.Serialize(payload);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(effectiveTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/chat")
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var elapsed = ElapsedMs(started);

            if (!resp.IsSuccessStatusCode)
                return new OllamaResponse(null, null, elapsed, $"ollama HTTP {(int)resp.StatusCode}: {Clip(body)}");

            return ParseResponse(body, elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new OllamaResponse(null, null, ElapsedMs(started), $"ollama timed out after {(int)effectiveTimeout.TotalSeconds}s");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new OllamaResponse(null, null, ElapsedMs(started), $"ollama failed: {ex.Message}");
        }
    }

    private static OllamaResponse ParseResponse(string body, long elapsedMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new OllamaResponse(null, null, elapsedMs, "ollama returned non-object JSON");

            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String
                && err.GetString() is { Length: > 0 } errText)
                return new OllamaResponse(null, null, elapsedMs, $"ollama error: {errText}");

            string? content = null;
            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object
                && msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                content = StripThinkTags(c.GetString() ?? "");

            var promptEval = GetLong(root, "prompt_eval_count");
            var evalCount = GetLong(root, "eval_count");
            TokenUsage? tokens = promptEval > 0 || evalCount > 0
                ? new TokenUsage(promptEval, 0, 0, evalCount, 0)
                : null;

            if (string.IsNullOrWhiteSpace(content))
                return new OllamaResponse(null, tokens, elapsedMs, "ollama returned empty content");

            return new OllamaResponse(content, tokens, elapsedMs, null);
        }
        catch (JsonException)
        {
            return new OllamaResponse(null, null, elapsedMs, "ollama returned unreadable JSON");
        }
    }

    /// <summary>Removes <c>&lt;think&gt;...&lt;/think&gt;</c> blocks emitted if a model ignores <c>think: false</c>.</summary>
    public static string StripThinkTags(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var stripped = ThinkBlock().Replace(text, "");
        return stripped.Trim();
    }

    private long ElapsedMs(long started) => Math.Max(0, (long)_time.GetElapsedTime(started).TotalMilliseconds);

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? Math.Max(0, n)
            : 0;

    private static string Clip(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length > 300 ? t[..300] + "..." : t;
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}
