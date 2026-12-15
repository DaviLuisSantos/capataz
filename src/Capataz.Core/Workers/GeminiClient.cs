using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

public sealed record GeminiGroundingSource(string Title, string Uri);

public sealed record GeminiResponse(
    string? Content,
    TokenUsage? Tokens,
    decimal? CostUsd,
    long DurationMs,
    IReadOnlyList<GeminiGroundingSource> Sources,
    string? Error,
    bool RateLimited = false,
    bool DailyQuotaExhausted = false,
    bool ModelUnavailable = false,
    string? Model = null /* the one that gave this answer, which may not be the one asked for */);

/// <summary>Google Gemini REST API client (<c>generateContent</c>), used for lead planning, routing, diff critique and Google Search grounding.</summary>
public interface IGeminiClient
{
    bool IsAvailable { get; }
    string DefaultModel { get; }
    string RouterModel { get; }
    string CriticModel { get; }
    string ResearchModel { get; }
    string? RouterEffort => null;
    string? CriticEffort => null;

    /// <param name="failover">
    /// The free models to try after <paramref name="model"/>, in order; empty = none, null = those of
    /// <see cref="GeminiOptions.FreeModels"/>.
    /// </param>
    Task<GeminiResponse> GenerateAsync(
        string prompt,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        bool googleSearch = false,
        string? thinkingLevel = null,
        IReadOnlyList<string>? failover = null);
}

public sealed class GeminiClient(
    IOptions<CapatazOptions> options,
    HttpClient? http = null,
    TimeProvider? time = null,
    Func<string, string?>? environment = null,
    IFreeQuotaTracker? freeQuota = null) : IGeminiClient
{
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;

    /// <summary>True when <paramref name="model"/> is non-empty and starts (prefix match, case-insensitive) with any non-empty free-model prefix.</summary>
    public static bool IsAllowedFreeModel(string? model, IReadOnlyList<string> freeModels)
    {
        if (string.IsNullOrWhiteSpace(model) || freeModels is null)
            return false;
        var name = model.Trim();
        foreach (var prefix in freeModels)
        {
            if (!string.IsNullOrWhiteSpace(prefix) && name.StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool IsAvailable => options.Value.Gemini.Enabled && !string.IsNullOrWhiteSpace(ResolveApiKey());

    private string FirstFreeModel() =>
        options.Value.Gemini.FreeModels?
            .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))?.Trim()
        ?? "gemini-4-hydrogen";

    private string ResolveConfiguredModel(string? configured, string fallback)
    {
        var o = options.Value.Gemini;
        var candidate = Clean(configured) ?? fallback;
        if (o.FreeTierOnly && !IsAllowedFreeModel(candidate, o.FreeModels))
            return FirstFreeModel();
        return candidate;
    }

    public string DefaultModel => ResolveConfiguredModel(options.Value.Gemini.Model, "gemini-4-hydrogen");

    public string RouterModel => ResolveConfiguredModel(options.Value.Gemini.RouterModel, DefaultModel);

    public string CriticModel => ResolveConfiguredModel(options.Value.Gemini.CriticModel, DefaultModel);

    public string ResearchModel => ResolveConfiguredModel(options.Value.Gemini.ResearchModel, "gemini-3.8-flash");

    public string? RouterEffort => Clean(options.Value.Gemini.RouterEffort);

    public string? CriticEffort => Clean(options.Value.Gemini.CriticEffort);

    public async Task<GeminiResponse> GenerateAsync(
        string prompt,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        bool googleSearch = false,
        string? thinkingLevel = null,
        IReadOnlyList<string>? failover = null)
    {
        var started = _time.GetTimestamp();
        var o = options.Value.Gemini;
        if (!o.Enabled)
            return new GeminiResponse(null, null, null, ElapsedMs(started), [], "gemini is not enabled");

        var varName = string.IsNullOrWhiteSpace(o.ApiKeyVariable) ? "GEMINI_API_KEY" : o.ApiKeyVariable.Trim();
        var apiKey = _env(varName)?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new GeminiResponse(null, null, null, ElapsedMs(started), [],
                $"gemini API key not found in environment variable '{varName}'");

        var baseUrl = string.IsNullOrWhiteSpace(o.BaseUrl)
            ? "https://generativelanguage.googleapis.com/v1beta"
            : o.BaseUrl.Trim().TrimEnd('/');
        var effectiveModel = Clean(model) ?? DefaultModel;
        if (o.FreeTierOnly && !IsAllowedFreeModel(effectiveModel, o.FreeModels))
            return new GeminiResponse(null, null, null, ElapsedMs(started), [],
                $"gemini model '{effectiveModel}' is blocked while Gemini:FreeTierOnly is enabled");

        var candidates = BuildCandidates(effectiveModel, o, !string.IsNullOrWhiteSpace(jsonSchema) || googleSearch, failover);
        var estimatedInputTokens = Math.Max(1, prompt.Length / 4);
        var effectiveTimeout = timeout > TimeSpan.Zero
            ? timeout
            : TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds));

        // One silent model must not use up the time of the others.
        var perAttempt = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds)).Ticks, effectiveTimeout.Ticks / 2));

        GeminiResponse? lastFailure = null;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            if (o.FreeTierOnly && freeQuota is not null)
            {
                var gate = freeQuota.CanAccept("gemini", candidate, estimatedInputTokens);
                if (!gate.Allowed)
                {
                    lastFailure = new GeminiResponse(null, null, null, ElapsedMs(started), [],
                        $"gemini free quota blocked: {gate.Reason ?? "quota unavailable"}", RateLimited: true);
                    continue;
                }
            }

            var remaining = effectiveTimeout - _time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return lastFailure ?? new GeminiResponse(null, null, null, ElapsedMs(started), [],
                    $"gemini timed out after {(int)effectiveTimeout.TotalSeconds}s");

            var attempt = await SendSingleAsync(
                baseUrl, apiKey, o, candidate, prompt, jsonSchema, googleSearch, thinkingLevel,
                estimatedInputTokens, remaining < perAttempt ? remaining : perAttempt, started, ct).ConfigureAwait(false)
                with { Model = candidate };

            if (attempt.Error is null)
                return attempt;

            lastFailure = attempt;
            if (!o.FreeTierOnly || !(attempt.RateLimited || attempt.ModelUnavailable) || ct.IsCancellationRequested)
                return attempt;
        }

        return lastFailure ?? new GeminiResponse(null, null, null, ElapsedMs(started), [],
            "gemini: no free model available", RateLimited: true);
    }

    private static List<string> BuildCandidates(string primary, GeminiOptions o, bool needsStructuredOrSearch, IReadOnlyList<string>? failover)
    {
        var list = new List<string> { primary };
        if (!o.FreeTierOnly || o.FreeModels is not { Count: > 0 })
            return list;

        var seen = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        // The main model plans and has the smallest free allowance (20 a day for Hydrogen): a router, critic or research
        // call that fails on its own model must not spend it.
        if (Clean(o.Model) is { } main)
            seen.Add(main);
        foreach (var raw in failover?.Where(f => IsAllowedFreeModel(f, o.FreeModels)) ?? o.FreeModels)
        {
            var m = Clean(raw);
            if (m is null || !seen.Add(m))
                continue;
            if (needsStructuredOrSearch && m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(m);
        }
        return list;
    }

    private async Task<GeminiResponse> SendSingleAsync(
        string baseUrl,
        string apiKey,
        GeminiOptions o,
        string effectiveModel,
        string prompt,
        string? jsonSchema,
        bool googleSearch,
        string? thinkingLevel,
        int estimatedInputTokens,
        TimeSpan effectiveTimeout,
        long started,
        CancellationToken ct)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["contents"] = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new[] { new { text = prompt } },
                    },
                },
            };

            if (googleSearch)
            {
                payload["tools"] = new[]
                {
                    new { googleSearch = new { } },
                };
            }

            var generationConfig = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(jsonSchema))
            {
                using var schemaDoc = JsonDocument.Parse(jsonSchema);
                generationConfig["responseMimeType"] = "application/json";
                generationConfig["responseJsonSchema"] = schemaDoc.RootElement.Clone();
            }
            if (Clean(thinkingLevel) is { } level)
                generationConfig["thinkingConfig"] = new { thinkingLevel = level };
            if (generationConfig.Count > 0)
                payload["generationConfig"] = generationConfig;

            var jsonBody = JsonSerializer.Serialize(payload);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(effectiveTimeout);

            var endpoint = $"{baseUrl}/models/{Uri.EscapeDataString(effectiveModel)}:generateContent";
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("x-goog-api-key", apiKey);

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var elapsed = ElapsedMs(started);

            if (!resp.IsSuccessStatusCode)
            {
                var errMsg = TryExtractErrorMessage(body) ?? Clip(body);
                var rateLimited = (int)resp.StatusCode == 429;
                var daily = rateLimited && IsDailyQuotaError(body, errMsg);
                freeQuota?.RecordAttempt("gemini", effectiveModel, estimatedInputTokens, rateLimited, daily,
                    cooldownSeconds: rateLimited && !daily ? 60 : null);
                var hint = rateLimited && !daily && !WorkerFailures.SaysShortLimit(errMsg)
                    ? " (per minute rate limit)"
                    : "";
                return new GeminiResponse(null, null, null, elapsed, [], $"gemini HTTP {(int)resp.StatusCode}: {errMsg}{hint}",
                    RateLimited: rateLimited, DailyQuotaExhausted: daily,
                    ModelUnavailable: IsModelUnavailable((int)resp.StatusCode));
            }

            var parsed = ParseResponse(body, o, effectiveModel, elapsed, _time.GetUtcNow());
            freeQuota?.RecordAttempt("gemini", effectiveModel, parsed.Tokens?.InputTokens ?? estimatedInputTokens,
                parsed.RateLimited, parsed.DailyQuotaExhausted,
                cooldownSeconds: parsed.RateLimited && !parsed.DailyQuotaExhausted ? 60 : null);
            return parsed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new GeminiResponse(null, null, null, ElapsedMs(started), [],
                $"gemini timed out after {(int)effectiveTimeout.TotalSeconds}s", ModelUnavailable: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new GeminiResponse(null, null, null, ElapsedMs(started), [], $"gemini failed: {ex.Message}",
                ModelUnavailable: ex is HttpRequestException or IOException);
        }
    }

    /// <summary>This model cannot answer now (not served, overloaded, down), while another one of the same key may.</summary>
    internal static bool IsModelUnavailable(int status) => status is 404 or 408 or >= 500;

    internal static bool IsDailyQuotaError(string? body, string? errMsg)
    {
        foreach (var marker in new[] { "per day", "RequestsPerDay", "RPD", "daily", "GenerateRequestsPerDay" })
        {
            if (!string.IsNullOrEmpty(body) && body.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(errMsg) && errMsg.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private string? ResolveApiKey()
    {
        var varName = string.IsNullOrWhiteSpace(options.Value.Gemini.ApiKeyVariable)
            ? "GEMINI_API_KEY"
            : options.Value.Gemini.ApiKeyVariable.Trim();
        return _env(varName)?.Trim();
    }

    private static GeminiResponse ParseResponse(
        string body, GeminiOptions o, string model, long elapsedMs, DateTimeOffset at)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new GeminiResponse(null, null, null, elapsedMs, [], "gemini returned non-object JSON");

            if (ExtractApiError(root) is { } errMsg)
                return new GeminiResponse(null, null, null, elapsedMs, [], $"gemini error: {errMsg}");

            TokenUsage? tokens = null;
            decimal? costUsd = null;
            if (root.TryGetProperty("usageMetadata", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                var input = GetLong(usageEl, "promptTokenCount");
                var cached = GetLong(usageEl, "cachedContentTokenCount");
                var candidates = GetLong(usageEl, "candidatesTokenCount");
                var thoughts = GetLong(usageEl, "thoughtsTokenCount");
                var output = candidates + thoughts;
                if (input > 0 || cached > 0 || output > 0)
                {
                    tokens = new TokenUsage(input, cached, 0, output, thoughts);
                    var price = o.ResolvePrice(model);
                    costUsd = PriceCalculator.Cost(price, cached, Math.Max(0, input - cached), output, at);
                }
            }

            string? content = null;
            List<GeminiGroundingSource> sources = [];
            if (root.TryGetProperty("candidates", out var candidatesEl)
                && candidatesEl.ValueKind == JsonValueKind.Array
                && candidatesEl.GetArrayLength() > 0)
            {
                var first = candidatesEl[0];
                content = ExtractCandidateText(first);
                sources = ExtractGroundingSources(first);
            }

            if (string.IsNullOrWhiteSpace(content))
                return new GeminiResponse(null, tokens, costUsd, elapsedMs, sources, "gemini returned empty content",
                    ModelUnavailable: true);

            return new GeminiResponse(content, tokens, costUsd, elapsedMs, sources, null);
        }
        catch (JsonException)
        {
            return new GeminiResponse(null, null, null, elapsedMs, [], "gemini returned unreadable JSON");
        }
    }

    private static string? ExtractCandidateText(JsonElement candidate)
    {
        if (!candidate.TryGetProperty("content", out var contentEl)
            || contentEl.ValueKind != JsonValueKind.Object
            || !contentEl.TryGetProperty("parts", out var partsEl)
            || partsEl.ValueKind != JsonValueKind.Array)
            return null;

        var answer = new StringBuilder();
        var fallbackAll = new StringBuilder();
        foreach (var part in partsEl.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object
                || !part.TryGetProperty("text", out var textEl)
                || textEl.ValueKind != JsonValueKind.String)
                continue;

            var text = textEl.GetString();
            if (string.IsNullOrEmpty(text))
                continue;

            fallbackAll.Append(text);
            var isThought = part.TryGetProperty("thought", out var thoughtEl)
                && thoughtEl.ValueKind == JsonValueKind.True;
            if (!isThought)
                answer.Append(text);
        }

        var chosen = answer.Length > 0 ? answer.ToString() : fallbackAll.ToString();
        return string.IsNullOrWhiteSpace(chosen) ? null : chosen.Trim();
    }

    private static List<GeminiGroundingSource> ExtractGroundingSources(JsonElement candidate)
    {
        var list = new List<GeminiGroundingSource>();
        if (!candidate.TryGetProperty("groundingMetadata", out var gm)
            || gm.ValueKind != JsonValueKind.Object
            || !gm.TryGetProperty("groundingChunks", out var chunks)
            || chunks.ValueKind != JsonValueKind.Array)
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in chunks.EnumerateArray())
        {
            if (chunk.ValueKind != JsonValueKind.Object
                || !chunk.TryGetProperty("web", out var web)
                || web.ValueKind != JsonValueKind.Object)
                continue;

            var uri = web.TryGetProperty("uri", out var uriEl) && uriEl.ValueKind == JsonValueKind.String
                ? uriEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(uri) || !seen.Add(uri))
                continue;

            var title = web.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                ? titleEl.GetString()?.Trim()
                : null;
            list.Add(new GeminiGroundingSource(string.IsNullOrWhiteSpace(title) ? uri : title, uri));
        }

        return list;
    }

    private static string? TryExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ExtractApiError(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractApiError(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var err))
            return null;
        if (err.ValueKind == JsonValueKind.String)
            return err.GetString();
        if (err.ValueKind == JsonValueKind.Object
            && err.TryGetProperty("message", out var msg)
            && msg.ValueKind == JsonValueKind.String)
        {
            var baseMsg = msg.GetString();
            if (string.IsNullOrWhiteSpace(baseMsg))
                return baseMsg;
            if (err.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                var extras = new List<string>();
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind != JsonValueKind.Object) continue;
                    if (detail.TryGetProperty("retryDelay", out var rd) && rd.ValueKind == JsonValueKind.String && rd.GetString() is { Length: > 0 } delay)
                        extras.Add($"retry in {delay}");
                    if (detail.TryGetProperty("violations", out var viols) && viols.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in viols.EnumerateArray())
                        {
                            if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("quotaId", out var qid) && qid.ValueKind == JsonValueKind.String && qid.GetString() is { Length: > 0 } id)
                                extras.Add(id);
                        }
                    }
                }
                if (extras.Count > 0)
                    return $"{baseMsg} [{string.Join(", ", extras.Distinct(StringComparer.Ordinal))}]";
            }
            return baseMsg;
        }
        return null;
    }

    private long ElapsedMs(long started) => Math.Max(0, (long)_time.GetElapsedTime(started).TotalMilliseconds);

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? Math.Max(0, n)
            : 0;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Clip(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length > 300 ? t[..300] + "..." : t;
    }
}
