using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Privacy;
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
    string? Model = null /* the one that gave this answer, which may not be the one asked for */)
{
    /// <summary>A 429 with Google Search on: the quota used up may be the search's, and the model may still answer without it.</summary>
    internal bool SearchLimited { get; init; }
}

/// <summary>Google Gemini REST API client (<c>streamGenerateContent</c>), used for lead planning, routing, diff critique and Google Search grounding.</summary>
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
    /// <param name="onDelta">
    /// Receives the text of the answer as it streams, never the thoughts. It gets the pieces of one model only: after a
    /// model that sent some fails, the next one is not passed on.
    /// </param>
    Task<GeminiResponse> GenerateAsync(
        string prompt,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        bool googleSearch = false,
        string? thinkingLevel = null,
        IReadOnlyList<string>? failover = null,
        Func<string, ValueTask>? onDelta = null);

    /// <summary><see cref="GenerateAsync"/> with image files after the prompt; models that take no image are left out.</summary>
    Task<GeminiResponse> GenerateWithImagesAsync(
        string prompt,
        IReadOnlyList<CompletionImage> images,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        string? thinkingLevel = null) =>
        Task.FromResult(new GeminiResponse(null, null, null, 0, [], "this gemini client takes no images"));
}

public sealed class GeminiClient(
    IOptions<CapatazOptions> options,
    TimeProvider time,
    IFreeQuotaTracker freeQuota,
    HttpClient? http = null,
    Func<string, string?>? environment = null) : IGeminiClient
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

    public Task<GeminiResponse> GenerateAsync(
        string prompt,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        bool googleSearch = false,
        string? thinkingLevel = null,
        IReadOnlyList<string>? failover = null,
        Func<string, ValueTask>? onDelta = null) =>
        RunAsync(prompt, null, jsonSchema, timeout, ct, model, googleSearch, thinkingLevel, failover, onDelta);

    public Task<GeminiResponse> GenerateWithImagesAsync(
        string prompt,
        IReadOnlyList<CompletionImage> images,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model = null,
        string? thinkingLevel = null) =>
        RunAsync(prompt, images, jsonSchema, timeout, ct, model, false, thinkingLevel, null, null);

    private async Task<GeminiResponse> RunAsync(
        string prompt,
        IReadOnlyList<CompletionImage>? images,
        string? jsonSchema,
        TimeSpan timeout,
        CancellationToken ct,
        string? model,
        bool googleSearch,
        string? thinkingLevel,
        IReadOnlyList<string>? failover,
        Func<string, ValueTask>? onDelta)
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

        var hasImages = images is { Count: > 0 };
        var candidates = BuildCandidates(
            effectiveModel, o, !string.IsNullOrWhiteSpace(jsonSchema) || googleSearch || hasImages, failover);
        var mayUse = DataScope.ModelFilter("gemini");
        candidates.RemoveAll(m => !mayUse(m));
        IReadOnlyList<InlineImage>? inline = null;
        if (hasImages)
        {
            // The failover list already left them out; the model asked for may be one too.
            candidates.RemoveAll(m => m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase));
            if (candidates.Count == 0)
                return new GeminiResponse(null, null, null, ElapsedMs(started), [],
                    $"gemini model '{effectiveModel}' takes no images");

            var (read, readError) = await InlineImage.ReadAsync(images!, ct).ConfigureAwait(false);
            if (readError is not null)
                return new GeminiResponse(null, null, null, ElapsedMs(started), [], $"gemini {readError}");
            inline = read;
        }
        var estimatedInputTokens = Math.Max(1, prompt.Length / 4);
        var effectiveTimeout = timeout > TimeSpan.Zero
            ? timeout
            : TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds));

        // One silent model must not use up the time of the others.
        var perAttempt = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds)).Ticks, effectiveTimeout.Ticks / 2));

        GeminiResponse? lastFailure = null;
        // Once a model's text was passed on, the text of another would be read as its continuation.
        var passedOn = false;
        // The soonest a model held back only for a minute is free again; null once one was called.
        TimeSpan? soonest = null;
        var called = false;
        var freeLimits = new FreeLimits();
        for (var i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i == candidates.Count)
            {
                // Every model is held back for a moment: a long call (a plan) waits, a short one goes to another provider.
                if (called || soonest is not { } wait || wait > (effectiveTimeout - _time.GetElapsedTime(started)) / 2)
                    break;
                await Task.Delay(wait, _time, ct).ConfigureAwait(false);
                soonest = null;
                i = 0;
            }
            var candidate = candidates[i];

            if (o.FreeTierOnly && freeQuota is not null)
            {
                var gate = freeQuota.TryStart("gemini", candidate, estimatedInputTokens);
                if (!gate.Allowed)
                {
                    if (FreeQuotaPacing.WaitOf(gate, _time) is { } back && (soonest is null || back < soonest))
                        soonest = back;
                    lastFailure = new GeminiResponse(null, null, null, ElapsedMs(started), [],
                        $"gemini free quota blocked: {gate.Reason ?? "quota unavailable"}", RateLimited: true);
                    continue;
                }
            }

            var remaining = effectiveTimeout - _time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                freeLimits.Settle();
                return lastFailure ?? new GeminiResponse(null, null, null, ElapsedMs(started), [],
                    $"gemini timed out after {(int)effectiveTimeout.TotalSeconds}s");
            }

            called = true;
            Func<string, ValueTask>? forward = onDelta is null || passedOn
                ? null
                : piece =>
                {
                    passedOn = true;
                    return onDelta(piece);
                };
            var attempt = await SendSingleAsync(
                baseUrl, apiKey, o, candidate, prompt, inline, jsonSchema, googleSearch, thinkingLevel,
                estimatedInputTokens, remaining < perAttempt ? remaining : perAttempt, started, forward, freeLimits, ct).ConfigureAwait(false)
                with { Model = candidate };

            if (attempt.Error is null)
                return attempt;

            lastFailure = attempt;
            // The search has its own quota, the same for every model: each other try would spend one of the few calls of the job.
            if (attempt.SearchLimited && FreeCallContext.Current is { Enforcing: true })
                return attempt;
            if (!o.FreeTierOnly || !(attempt.RateLimited || attempt.ModelUnavailable) || ct.IsCancellationRequested)
                return attempt;
        }

        freeLimits.Settle();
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
        IReadOnlyList<InlineImage>? images,
        string? jsonSchema,
        bool googleSearch,
        string? thinkingLevel,
        int estimatedInputTokens,
        TimeSpan effectiveTimeout,
        long started,
        Func<string, ValueTask>? onDelta,
        FreeLimits freeLimits,
        CancellationToken ct)
    {
        // A daily allowance comes back with the quota day, which the tracker knows once the 429 is recorded.
        void Limited(bool daily, int seconds)
        {
            if (o.FreeTierOnly && !googleSearch)
                freeLimits.AddRateLimit("gemini", effectiveModel, daily && freeQuota is not null
                    ? freeQuota.GetSnapshot("gemini", effectiveModel).ResetsAt : _time.GetUtcNow().AddSeconds(seconds));
        }
        using var limits = new StreamLimits(effectiveTimeout, o.FirstTokenTimeoutSeconds, _time, ct);
        try
        {
            var parts = new List<object> { new { text = prompt } };
            foreach (var image in images ?? [])
                parts.Add(new { inlineData = new { mimeType = image.Mime, data = image.Data } });
            var payload = new Dictionary<string, object?>
            {
                ["contents"] = new[]
                {
                    new
                    {
                        role = "user",
                        parts,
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
            var thinkingConfig = new Dictionary<string, object?>();
            if (Clean(thinkingLevel) is { } level)
                thinkingConfig["thinkingLevel"] = level;
            // The thought summaries are the only sign of life of a model that thinks before it writes.
            if (o.FirstTokenTimeoutSeconds > 0 && SummarizesThoughts(effectiveModel))
                thinkingConfig["includeThoughts"] = true;
            if (thinkingConfig.Count > 0)
                generationConfig["thinkingConfig"] = thinkingConfig;
            if (generationConfig.Count > 0)
                payload["generationConfig"] = generationConfig;

            var jsonBody = JsonSerializer.Serialize(payload);
            var endpoint = $"{baseUrl}/models/{Uri.EscapeDataString(effectiveModel)}:streamGenerateContent?alt=sse";
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("x-goog-api-key", apiKey);

            using var resp = await FreeCallContext.SendAsync(_http, req, HttpCompletionOption.ResponseHeadersRead, limits.Token, "gemini", effectiveModel, freeQuota, o.FreeTierOnly).ConfigureAwait(false);
            string? body;
            if (resp.IsSuccessStatusCode && ServerSentEvents.IsStream(resp))
            {
                var policy = options.Value.StuckDetection;
                var repetition = policy.Enabled ? new StreamRepetition(policy.StopRepeatedText) : null;
                body = await ReadStreamAsync(resp, limits, onDelta, repetition).ConfigureAwait(false);
                if (body is null && repetition?.Detected == true && policy.StopRepeatedText)
                {
                    freeQuota?.RecordAttempt("gemini", effectiveModel, estimatedInputTokens, false, false);
                    return new GeminiResponse(null, null, null, ElapsedMs(started), [], "stuck_loop: repeated response blocks");
                }
                if (body is null)
                    return new GeminiResponse(null, null, null, ElapsedMs(started), [], "gemini returned an incomplete stream",
                        ModelUnavailable: true);
            }
            else
            {
                // An error, or a server that answers in one piece.
                limits.TokenArrived();
                body = await resp.Content.ReadAsStringAsync(limits.Token).ConfigureAwait(false);
            }
            var elapsed = ElapsedMs(started);

            if (!resp.IsSuccessStatusCode)
            {
                var errMsg = TryExtractErrorMessage(body) ?? Clip(body);
                var rateLimited = (int)resp.StatusCode == 429;
                var daily = rateLimited && IsDailyQuotaError(body, errMsg);
                // Refused with the search on, the quota may be the search's: the model may still answer without it.
                if (!(rateLimited && googleSearch))
                    freeQuota?.RecordAttempt("gemini", effectiveModel, estimatedInputTokens, rateLimited, daily,
                        cooldownSeconds: rateLimited && !daily ? RetrySeconds(resp, body, _time.GetUtcNow())
                            : (int)resp.StatusCode == 503 ? OverloadedCooldownSeconds : null);
                if (rateLimited)
                    Limited(daily, RetrySeconds(resp, body, _time.GetUtcNow()));
                var hint = rateLimited && !daily && !WorkerFailures.SaysShortLimit(errMsg) && !SaysAccountMoney(errMsg)
                    ? " (per minute rate limit)"
                    : "";
                return new GeminiResponse(null, null, null, elapsed, [], $"gemini HTTP {(int)resp.StatusCode}: {errMsg}{hint}",
                    RateLimited: rateLimited, DailyQuotaExhausted: daily,
                    ModelUnavailable: IsModelUnavailable((int)resp.StatusCode)) { SearchLimited = rateLimited && googleSearch };
            }

            var parsed = ParseResponse(body, o, effectiveModel, elapsed, _time.GetUtcNow());
            freeQuota?.RecordAttempt("gemini", effectiveModel, parsed.Tokens?.InputTokens ?? estimatedInputTokens,
                parsed.RateLimited, parsed.DailyQuotaExhausted,
                cooldownSeconds: parsed.RateLimited && !parsed.DailyQuotaExhausted ? RetrySeconds(resp, body, _time.GetUtcNow()) : null);
            if (parsed.RateLimited)
                Limited(parsed.DailyQuotaExhausted, RetrySeconds(resp, body, _time.GetUtcNow()));
            return parsed;
        }
        catch (FreeCallContext.Refused refused) when (refused.Limit is not null)
        {
            freeLimits.Add(refused.Limit);
            return new GeminiResponse(null, null, null, ElapsedMs(started), [],
                $"gemini free quota of the job reached: {refused.Limit.Detail}", RateLimited: true);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || FreeCallContext.Current?.Paused == true)
        {
            if (ex is not FreeCallContext.Refused && o.FreeTierOnly
                && FreeCallContext.Current?.Paused != true)
                freeQuota?.RecordAttempt("gemini", effectiveModel, estimatedInputTokens, false, false);
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (o.FreeTierOnly)
                freeQuota?.RecordAttempt("gemini", effectiveModel, estimatedInputTokens, false, false);
            return new GeminiResponse(null, null, null, ElapsedMs(started), [],
                limits.NoFirstToken
                    ? $"gemini timed out: no first token in {o.FirstTokenTimeoutSeconds}s"
                    : $"gemini timed out after {(int)effectiveTimeout.TotalSeconds}s", ModelUnavailable: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (o.FreeTierOnly)
                freeQuota?.RecordAttempt("gemini", effectiveModel, estimatedInputTokens, false, false);
            return new GeminiResponse(null, null, null, ElapsedMs(started), [], $"gemini failed: {ex.Message}",
                ModelUnavailable: ex is HttpRequestException or IOException);
        }
    }

    /// <summary>Gemini 3 and later always think and can stream a summary of it; older ones and gemma may refuse the option.</summary>
    private static bool SummarizesThoughts(string model) =>
        model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("gemini-1", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Puts the chunks of a streamed answer together in the shape of a <c>generateContent</c> body: the text without the
    /// thoughts, every grounding source and the last usage. Null when the stream ended before the model did.
    /// </summary>
    private static async Task<string?> ReadStreamAsync(
        HttpResponseMessage response, StreamLimits limits, Func<string, ValueTask>? onDelta, StreamRepetition? repetition)
    {
        var text = new StringBuilder();
        var sources = new List<JsonElement>();
        JsonElement? usage = null;
        var ended = false;
        await foreach (var data in ServerSentEvents.DataAsync(response, limits.Token).ConfigureAwait(false))
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                return data; // read, and refused, like any other unreadable body
            }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
                    return data;
                // Each chunk has the usage so far, so the last one has it all.
                if (root.TryGetProperty("usageMetadata", out var u) && u.ValueKind == JsonValueKind.Object)
                    usage = u.Clone();
                // A blocked prompt gets no candidate, and nothing after it.
                ended |= root.TryGetProperty("promptFeedback", out var feedback) && feedback.ValueKind == JsonValueKind.Object
                    && feedback.TryGetProperty("blockReason", out _);
                if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array
                    || candidates.GetArrayLength() == 0 || candidates[0].ValueKind != JsonValueKind.Object)
                    continue;

                var candidate = candidates[0];
                ended |= candidate.TryGetProperty("finishReason", out var reason) && reason.ValueKind == JsonValueKind.String;
                if (candidate.TryGetProperty("groundingMetadata", out var grounding) && grounding.ValueKind == JsonValueKind.Object
                    && grounding.TryGetProperty("groundingChunks", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
                    sources.AddRange(chunks.EnumerateArray().Select(c => c.Clone()));
                if (!candidate.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object
                    || !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("text", out var t)
                        || t.ValueKind != JsonValueKind.String || t.GetString() is not { Length: > 0 } piece)
                        continue;
                    limits.TokenArrived();
                    if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True)
                        continue;
                    if (repetition?.Stop(piece) == true)
                        return null;
                    text.Append(piece);
                    if (onDelta is not null)
                        await onDelta(piece).ConfigureAwait(false);
                }
            }
        }

        if (!ended)
            return null;
        return JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new { role = "model", parts = new[] { new { text = text.ToString() } } },
                    groundingMetadata = new { groundingChunks = sources },
                },
            },
            usageMetadata = usage,
        });
    }

    /// <summary>
    /// How long a model that answered 503 (high demand) is left alone: Google may count the refused call against the day's allowance.
    /// </summary>
    internal const int OverloadedCooldownSeconds = 300;

    /// <summary>This model cannot answer now (not served, overloaded, down), while another one of the same key may.</summary>
    internal static bool IsModelUnavailable(int status) => status is 404 or 408 or >= 500;

    public static int RetrySeconds(HttpResponseMessage response, string body, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is not null)
            return OpenRouterClient.RetrySeconds(response, now);
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("retryDelay", out var delay)
                        && delay.ValueKind == JsonValueKind.String && delay.GetString() is { } value && value.EndsWith('s')
                        && decimal.TryParse(value.AsSpan(0, value.Length - 1), System.Globalization.NumberStyles.AllowDecimalPoint,
                            System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                        return (int)Math.Clamp(Math.Ceiling(seconds), 1m, 86400m);
                }
            }
        }
        catch (JsonException) { }
        return OpenRouterClient.RetrySeconds(response, now);
    }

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

    private static readonly Regex AccountMoneyPattern = new(
        @"\bcredits?\b|\bbalance\b|billing|prepay|\bsaldo\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Whether a 429 is about the account's credit or billing, which no minute clears. The sentence every Gemini 429
    /// carries ("check your plan and billing details") says nothing about it.
    /// </summary>
    internal static bool SaysAccountMoney(string message) =>
        AccountMoneyPattern.IsMatch(
            message.Replace("check your plan and billing details", "", StringComparison.OrdinalIgnoreCase));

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
            {
                // A failure after a stream started comes as a chunk, with HTTP 200: its code says what the status would.
                var code = root.GetProperty("error") is { ValueKind: JsonValueKind.Object } error ? (int)GetLong(error, "code") : 0;
                var daily = code == 429 && IsDailyQuotaError(body, errMsg);
                return new GeminiResponse(null, null, null, elapsedMs, [],
                    code > 0 ? $"gemini HTTP {code}: {errMsg}" : $"gemini error: {errMsg}",
                    RateLimited: code == 429, DailyQuotaExhausted: daily, ModelUnavailable: IsModelUnavailable(code));
            }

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
