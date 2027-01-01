using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capataz.Core.Api;
using Capataz.Core.Completions;
using Capataz.Core.Contracts;
using Capataz.Core.Privacy;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

/// <param name="Exhausted">Every model was rate limited (429) or unavailable.</param>
public sealed record OpenRouterResponse(
    string? Content,
    TokenUsage? Tokens,
    long DurationMs,
    string? Model,
    string? Error,
    bool Exhausted);

public interface IOpenRouterClient
{
    /// <summary>Enabled in the options and the API key is present.</summary>
    bool IsEnabled { get; }

    /// <summary>The first of the configured models.</summary>
    string Model { get; }

    /// <summary>With <paramref name="model"/>, that one is tried first and then the rest of the list.</summary>
    /// <param name="onDelta">
    /// Receives the text of the answer as it streams, never the reasoning. It gets the pieces of one model only: after a
    /// model that sent some fails, the next one is not passed on.
    /// </param>
    Task<OpenRouterResponse> ChatAsync(
        string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
        Func<string, ValueTask>? onDelta = null);

    /// <summary>There are models in <see cref="OpenRouterOptions.VisionModels"/>.</summary>
    bool AcceptsImages => false;

    /// <summary>
    /// <see cref="ChatAsync"/> with image files, on the vision models only: <paramref name="model"/> is tried first when
    /// it is one of them.
    /// </summary>
    Task<OpenRouterResponse> ChatWithImagesAsync(
        string prompt, IReadOnlyList<CompletionImage> images, string? jsonSchema, TimeSpan timeout, CancellationToken ct,
        string? model = null) =>
        Task.FromResult(new OpenRouterResponse(null, null, 0, null, "this openrouter client takes no images", false));
}

/// <summary>OpenRouter chat completions client, failing over through the configured (free) models.</summary>
public sealed partial class OpenRouterClient(
    IOptions<CapatazOptions> options,
    TimeProvider time,
    IFreeQuotaTracker freeQuota,
    HttpClient? http = null,
    Func<string, string?>? environment = null) : IOpenRouterClient
{
    private const string FallbackModel = "openrouter/free";

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;
    private readonly RequestRateWindow _rate = new(time ?? TimeProvider.System);

    // How the schema goes to each model that refused it; the others get it as json_schema.
    private readonly ConcurrentDictionary<string, SchemaWay> _schemaWays = new(StringComparer.OrdinalIgnoreCase);

    private enum SchemaWay { JsonSchema, JsonObject, PromptOnly }

    /// <param name="DailyFreeLimit">The account's daily allowance of free models is used up (<c>free-models-per-day</c>).</param>

    private sealed record Attempt(string? Content, TokenUsage? Tokens, string? Model, string? Error, bool TryNext, bool DailyFreeLimit = false, int? StatusCode = null, int? RetrySeconds = null, bool SchemaRefused = false);

    public static int RetrySeconds(HttpResponseMessage response, DateTimeOffset now)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? (retry?.Date - now) ?? TimeSpan.FromSeconds(Random.Shared.Next(60, 71));
        return (int)Math.Clamp(Math.Ceiling(delay.TotalSeconds), 1, 86400);
    }

    public bool IsEnabled => options.Value.OpenRouter.Enabled && ResolveApiKey() is not null;

    public string Model => Candidates(null)[0];

    public bool AcceptsImages => ChatCompletionsProtocol.VisionCandidates(options.Value.OpenRouter.VisionModels, null).Count > 0;

    public Task<OpenRouterResponse> ChatAsync(
        string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
        Func<string, ValueTask>? onDelta = null) =>
        RunAsync(prompt, null, jsonSchema, timeout, ct, model, onDelta);

    public Task<OpenRouterResponse> ChatWithImagesAsync(
        string prompt, IReadOnlyList<CompletionImage> images, string? jsonSchema, TimeSpan timeout, CancellationToken ct,
        string? model = null) =>
        RunAsync(prompt, images, jsonSchema, timeout, ct, model, null);

    private async Task<OpenRouterResponse> RunAsync(
        string prompt, IReadOnlyList<CompletionImage>? images, string? jsonSchema, TimeSpan timeout, CancellationToken ct,
        string? model, Func<string, ValueTask>? onDelta)
    {
        var started = _time.GetTimestamp();
        var o = options.Value.OpenRouter;
        if (!o.Enabled)
            return Failure("openrouter is not enabled", null, started);

        if (ResolveApiKey() is not { } apiKey)
            return Failure($"openrouter API key not found in environment variable '{ApiKeyVariable}'", null, started);

        var baseUrl = BaseUrl;
        var configured = TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds));
        var total = timeout > TimeSpan.Zero ? timeout : configured;
        // A long call (a plan) needs more than the limit of the short ones, and still leaves time for another model.
        var perAttempt = configured > total / 2 ? configured : total / 2;

        if (!string.IsNullOrWhiteSpace(jsonSchema))
        {
            try
            {
                using var schemaDoc = JsonDocument.Parse(jsonSchema);
            }
            catch (JsonException ex)
            {
                return Failure($"openrouter received an invalid JSON schema: {ex.Message}", null, started);
            }
        }

        string? lastModel = null;
        string? lastError = null;
        // A daily 429 takes out only the model that got it: others, and the free router, may still answer after it.
        var candidates = Candidates(model).ToList();
        IReadOnlyList<InlineImage>? inline = null;
        if (images is { Count: > 0 })
        {
            candidates = ChatCompletionsProtocol.VisionCandidates(o.VisionModels, model);
            if (candidates.Count == 0)
                return Failure("openrouter has no vision model configured", null, started);

            var (read, readError) = await InlineImage.ReadAsync(images, ct).ConfigureAwait(false);
            if (readError is not null)
                return Failure($"openrouter {readError}", null, started);
            inline = read;
        }
        candidates = candidates.Where(DataScope.ModelFilter("openrouter")).ToList();
        // Once a model's text was passed on, the text of another would be read as its continuation.
        var passedOn = false;

        // The soonest a model held back only for a minute is free again; null once one was called.
        TimeSpan? soonest = null;
        var called = false;
        var next = 0;
        var limits = new FreeLimits();
        Task<Attempt>? pending = null;
        bool TryCallNext(out OpenRouterResponse? end)
        {
            end = null;
            for (; next < candidates.Count; next++)
            {
                var candidate = candidates[next];
                // Per-model gate: a cooled-down/exhausted free model is skipped, the
                // next candidate (possibly another free model) is still tried. A
                // provider-wide daily exhaustion blocks every free model via the
                // tracker, while a paid candidate is not gated here.
                var free = OpenRouterLimits.IsFreeModel(candidate);
                var tracked = freeQuota is not null && free;
                if (tracked)
                {
                    var gate = freeQuota!.TryStart("openrouter", candidate);
                    if (!gate.Allowed)
                    {
                        if (FreeQuotaPacing.WaitOf(gate, _time) is { } back && (soonest is null || back < soonest))
                            soonest = back;
                        lastError = gate.Reason ?? "openrouter free quota exhausted";
                        lastModel = candidate;
                        continue;
                    }
                }

                var remaining = total - _time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    end = Failure($"openrouter timed out after {(int)total.TotalSeconds}s", lastModel, started);
                    return false;
                }

                // The free models share the window of the tracker, which the opencode runs count in too.
                if (!tracked && !_rate.TryTake(o.MaxRequestsPerMinute))
                {
                    end = Failure(
                        $"openrouter limit of {o.MaxRequestsPerMinute} requests per minute reached",
                        lastModel, started, exhausted: true);
                    return false;
                }

                lastModel = candidate;
                called = true;
                Func<string, ValueTask>? forward = onDelta is null || passedOn
                    ? null
                    : piece =>
                    {
                        passedOn = true;
                        return onDelta(piece);
                    };
                pending = SendAsync(
                    $"{baseUrl}/chat/completions", apiKey, candidate, prompt, inline, jsonSchema,
                    remaining < perAttempt ? remaining : perAttempt, forward, ct);
                next++;
                return true;
            }
            return false;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryCallNext(out var end))
            {
                if (end is not null)
                {
                    limits.Settle();
                    return end;
                }
                // Every model is held back for a moment: a long call (a plan) waits, a short one goes to another provider.
                if (called || soonest is not { } wait || wait > (total - _time.GetElapsedTime(started)) / 2)
                    break;
                await Task.Delay(wait, _time, ct).ConfigureAwait(false);
                soonest = null;
                next = 0;
                continue;
            }

            var candidate = lastModel!;
            Attempt attempt;
            try
            {
                attempt = await pending!.ConfigureAwait(false);
            }
            catch (FreeCallContext.Refused refused) when (refused.Limit is not null)
            {
                // The cap is of the account: the other free models would be refused too.
                limits.Add(refused.Limit);
                lastError = $"openrouter free quota of the job reached: {refused.Limit.Detail}";
                break;
            }
            catch (FreeCallContext.Refused)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                if (freeQuota is not null && OpenRouterLimits.IsFreeModel(candidate))
                    freeQuota.RecordAttempt("openrouter", candidate, 0, false, false);
                throw;
            }

            // Every free-model attempt counts toward the account's daily allowance, including 429s.
            if (freeQuota is not null && OpenRouterLimits.IsFreeModel(candidate))
                freeQuota.RecordAttempt("openrouter", candidate, attempt.Tokens?.InputTokens ?? 0,
                    rateLimited: attempt.StatusCode == 429,
                    dailyExhausted: attempt.DailyFreeLimit,
                    cooldownSeconds: attempt.StatusCode == 429 && !attempt.DailyFreeLimit ? attempt.RetrySeconds ?? 60 : null);

            if (attempt.StatusCode == 429 && OpenRouterLimits.IsFreeModel(candidate) && FreeCallContext.Current is { Enforcing: true })
            {
                limits.AddRateLimit("openrouter", candidate, attempt.DailyFreeLimit && freeQuota is not null
                    ? freeQuota.GetSnapshot("openrouter", candidate).ResetsAt
                    : _time.GetUtcNow().AddSeconds(attempt.RetrySeconds ?? 60));
                // Running out of free calls does not make the job pay for the next one.
                for (var i = candidates.Count - 1; i >= next; i--)
                    if (!OpenRouterLimits.IsFreeModel(candidates[i]))
                        candidates.RemoveAt(i);
            }
            if (attempt.Error is null)
            {
                return new OpenRouterResponse(
                    attempt.Content, attempt.Tokens, ElapsedMs(started), attempt.Model ?? candidate, null, false);
            }

            // The same model again, with the schema in the prompt: a call of its own, which the quotas count.
            if (attempt.SchemaRefused)
            {
                next--;
                lastError = attempt.Error;
                continue;
            }

            if (!attempt.TryNext)
                return Failure(attempt.Error, candidate, started);

            lastError = attempt.Error;
        }

        limits.Settle();
        return Failure($"openrouter: no model available; last error: {lastError}", lastModel, started, exhausted: true);
    }

    /// <summary>
    /// Probes <c>GET /key</c> only to learn whether the account is funded or on the free tier.
    /// Its amounts are USD, not free-request counts, so they never overwrite
    /// <c>UsedRequestsToday</c>; only the free-tier ceiling is trimmed (50/day) when applicable. Never throws.
    /// </summary>
    public async Task<bool> SyncKeyQuotaAsync(CancellationToken ct = default)
    {
        if (freeQuota is null || ResolveApiKey() is not { } apiKey || !options.Value.OpenRouter.SyncKeyEndpoint)
            return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/key");
            req.Headers.Add("Authorization", $"Bearer {apiKey}");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return false;

            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
                return false;

            var isFreeTier = data.TryGetProperty("is_free_tier", out var tier) && tier.ValueKind == JsonValueKind.True;
            var funded = GetDecimal(data, "limit_remaining") is { } left && left > 0
                || GetDecimal(data, "limit") is { } limit && limit > 0;
            var daily = options.Value.OpenRouter.DailyFreeLimit;
            if (isFreeTier && !funded && daily > 50)
            {
                // Unfunded free tier: 50 free requests/day. Keep the locally
                // counted usage; only the ceiling is adjusted.
                var current = freeQuota.GetSnapshot("openrouter");
                freeQuota.SyncProviderDailyUsage("openrouter", current.UsedRequestsToday, 50);
            }
            else if (!isFreeTier || funded)
            {
                // Funded account: leave the tracker counters/limit untouched.
                _ = daily;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Queries <c>GET /key</c> on OpenRouter for the active API key's spend and limits; returns null on missing key, timeout, or error.</summary>
    public async Task<KeySpendDto?> GetKeyUsageAsync(CancellationToken ct = default)
    {
        if (ResolveApiKey() is not { } apiKey)
            return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/key");
            req.Headers.Add("Authorization", $"Bearer {apiKey}");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
                return null;

            return new KeySpendDto(
                Provider: "openrouter",
                KeyHash: ApiKeyFingerprint.Of(apiKey),
                UsageUsd: GetDecimal(data, "usage"),
                UsageDailyUsd: GetDecimal(data, "usage_daily"),
                UsageWeeklyUsd: GetDecimal(data, "usage_weekly"),
                UsageMonthlyUsd: GetDecimal(data, "usage_monthly"),
                LimitUsd: GetDecimal(data, "limit"),
                LimitRemainingUsd: GetDecimal(data, "limit_remaining"),
                LocalSpentUsd: 0m);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<Attempt> SendAsync(
        string endpoint, string apiKey, string model, string prompt, IReadOnlyList<InlineImage>? images, string? schema,
        TimeSpan timeout, Func<string, ValueTask>? onDelta, CancellationToken ct)
    {
        var firstTokenSeconds = options.Value.OpenRouter.FirstTokenTimeoutSeconds;
        using var limits = new StreamLimits(timeout, firstTokenSeconds, _time, ct);
        try
        {
            var way = string.IsNullOrWhiteSpace(schema) ? SchemaWay.JsonSchema : _schemaWays.GetValueOrDefault(model);
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(StreamBody(model, prompt, images, schema, way), Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("Authorization", $"Bearer {apiKey}");
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "Capataz");
            req.Headers.TryAddWithoutValidation("X-Title", "Capataz");

            using var resp = await FreeCallContext.SendAsync(_http, req, HttpCompletionOption.ResponseHeadersRead, limits.Token, "openrouter", model, freeQuota, OpenRouterLimits.IsFreeModel(model)).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode && ServerSentEvents.IsStream(resp))
                return await ReadStreamAsync(resp, model, limits, onDelta).ConfigureAwait(false);

            // An error, or a server that answers in one piece.
            limits.TokenArrived();
            var answer = await resp.Content.ReadAsStringAsync(limits.Token).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
                return ParseResponse(answer, model);

            var status = (int)resp.StatusCode;
            var refused = status == 400 && !string.IsNullOrWhiteSpace(schema) && way != SchemaWay.PromptOnly && NamesSchema(answer);
            if (refused)
                _schemaWays[model] = way + 1;
            return new Attempt(null, null, null, $"openrouter HTTP {status} ({model}): {Clip(answer)}",
                IsUnavailable(status, answer), OpenRouterLimits.SaysDailyFreeLimit(answer), status, status == 429 ? RetrySeconds(resp, _time.GetUtcNow()) : null,
                SchemaRefused: refused);
        }
        catch (FreeCallContext.Refused)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && FreeCallContext.Current?.Paused != true)
        {
            return Failed(limits.NoFirstToken
                ? $"openrouter timed out: no first token in {firstTokenSeconds}s ({model})"
                : $"openrouter timed out after {(int)timeout.TotalSeconds}s ({model})", tryNext: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && FreeCallContext.Current?.Paused != true)
        {
            return Failed($"openrouter failed ({model}): {ex.Message}", tryNext: ex is HttpRequestException or IOException);
        }
    }

    /// <summary>The error is about the answer format, not about the rest of the request.</summary>
    private static bool NamesSchema(string answer) =>
        answer.Contains("response_format", StringComparison.OrdinalIgnoreCase)
        || answer.Contains("schema", StringComparison.OrdinalIgnoreCase)
        || answer.Contains("json_object", StringComparison.OrdinalIgnoreCase)
        || answer.Contains("structured output", StringComparison.OrdinalIgnoreCase);

    private static string StreamBody(string model, string prompt, IReadOnlyList<InlineImage>? images, string? schema, SchemaWay way)
    {
        var body = JsonNode.Parse(way == SchemaWay.JsonSchema
            ? ChatCompletionsProtocol.Body(model, prompt, schema, ChatCompletionsProtocol.JsonSchemaMode, images)
            : ChatCompletionsProtocol.Body(model, JsonText.WithSchema(prompt, schema!), way == SchemaWay.JsonObject ? schema : null,
                ChatCompletionsProtocol.JsonObjectMode, images))!;
        body["stream"] = true;
        // The usage comes in a chunk of its own, right before [DONE].
        body["stream_options"] = new JsonObject { ["include_usage"] = true };
        return body.ToJsonString();
    }

    /// <summary>Puts the deltas of a streamed answer together and reads them as an answer that came in one piece.</summary>
    private async Task<Attempt> ReadStreamAsync(
        HttpResponseMessage response, string model, StreamLimits limits, Func<string, ValueTask>? onDelta)
    {
        var policy = options.Value.StuckDetection;
        var repetition = policy.Enabled ? new StreamRepetition(policy.StopRepeatedText) : null;
        var content = new StringBuilder();
        string? answeredBy = null;
        JsonElement? usage = null;
        var ended = false;
        try
        {
            await foreach (var data in ServerSentEvents.DataAsync(response, limits.Token).ConfigureAwait(false))
            {
                if (data == "[DONE]")
                {
                    ended = true;
                    break;
                }

                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;
                // A failure after the headers were sent comes as a chunk, with HTTP 200.
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    return ParseResponse(data, model);

                answeredBy ??= GetString(root, "model");
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    usage = u.Clone();
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object)
                    continue;

                ended |= GetString(choices[0], "finish_reason") is not null;
                if (!choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    continue;
                var text = GetString(delta, "content");
                if (repetition?.Stop(text) == true)
                    return Failed("stuck_loop: repeated response blocks", tryNext: false);
                content.Append(text);
                // A model that reasons first is answering, even though its reasoning is not part of the content.
                if (!string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(GetString(delta, "reasoning")))
                    limits.TokenArrived();
                if (onDelta is not null && !string.IsNullOrEmpty(text))
                    await onDelta(text).ConfigureAwait(false);
            }
        }
        catch (JsonException)
        {
            return Failed($"openrouter returned unreadable JSON ({model})", tryNext: true);
        }

        if (!ended)
            return Failed($"openrouter returned an incomplete stream ({model})", tryNext: true);
        return ParseResponse(JsonSerializer.Serialize(new
        {
            model = answeredBy,
            choices = new[] { new { message = new { role = "assistant", content = content.ToString() } } },
            usage,
        }), model);
    }

    private static Attempt ParseResponse(string body, string model)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failed($"openrouter returned non-object JSON ({model})", tryNext: true);

            // Upstream failures can arrive with HTTP 200 and an "error" object in the body.
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = (int)GetLong(error, "code");
                var message = GetString(error, "message") ?? "unknown error";
                var fatal = code is >= 400 and < 500 && !IsUnavailable(code, message);
                return new Attempt(null, null, null, $"openrouter error {code} ({model}): {Clip(message)}", !fatal,
                    OpenRouterLimits.SaysDailyFreeLimit(message), code);
            }

            var parsed = ChatCompletionsProtocol.Parse(body);
            if (string.IsNullOrWhiteSpace(parsed.Content))
                return Failed($"openrouter returned empty content ({model})", tryNext: true);

            return new Attempt(parsed.Content, parsed.Tokens, Clean(parsed.Model), null, false);
        }
        catch (JsonException)
        {
            return Failed($"openrouter returned unreadable JSON ({model})", tryNext: true);
        }
    }

    /// <summary>
    /// Another model may answer: a retryable status, no endpoint for this one, or an error of the provider behind
    /// OpenRouter ("Provider returned error", even as a 400: an outage such as "DEGRADED function cannot be invoked").
    /// </summary>
    private static bool IsUnavailable(int status, string body) =>
        ChatCompletionsProtocol.IsRetryable((System.Net.HttpStatusCode)status)
        || body.Contains("No endpoints", StringComparison.OrdinalIgnoreCase)
        || body.Contains("Provider returned error", StringComparison.OrdinalIgnoreCase);

    private List<string> Candidates(string? preferred)
    {
        var list = new[] { preferred }
            .Concat(options.Value.OpenRouter.Models)
            .Select(Clean)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0)
            list.Add(FallbackModel);
        return list;
    }

    private string BaseUrl => Clean(options.Value.OpenRouter.BaseUrl)?.TrimEnd('/') ?? "https://openrouter.ai/api/v1";

    private string ApiKeyVariable => Clean(options.Value.OpenRouter.ApiKeyVariable) ?? "OPENROUTER_API_KEY";

    private string? ResolveApiKey() => Clean(_env(ApiKeyVariable));

    private OpenRouterResponse Failure(string error, string? model, long started, bool exhausted = false) =>
        new(null, null, ElapsedMs(started), model, error, exhausted);

    private static Attempt Failed(string error, bool tryNext, bool dailyFreeLimit = false) =>
        new(null, null, null, error, tryNext, dailyFreeLimit);

    private long ElapsedMs(long started) => Math.Max(0, (long)_time.GetElapsedTime(started).TotalMilliseconds);

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? Math.Max(0, n)
            : 0;

    private static decimal? GetDecimal(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n)
            ? n
            : null;

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Clip(string? text) => ChatCompletionsProtocol.Clip(text);
}

/// <summary>The limits of OpenRouter's free models, shared by its client and the OpenCode worker.</summary>
public static partial class OpenRouterLimits
{
    /// <summary>A free model: a <c>:free</c> variant or the free router <c>openrouter/free</c>, with or without a prefix.</summary>
    public static bool IsFreeModel(string? model) => Routing.UnifiedRouteSelector.IsFreeModel(model);

    /// <summary>
    /// Whether an error says the free allowance is used up and waiting a minute will not help: OpenRouter's
    /// <c>free-models-per-day</c> or OpenCode Zen's <c>FreeUsageLimitError</c> / <c>"Free usage limit reached"</c>.
    /// </summary>
    public static bool SaysDailyFreeLimit(string? text) => text is not null && DailyFreeLimit().IsMatch(text);

    [GeneratedRegex(@"free-models-per-day|FreeUsageLimitError|free usage limit reached", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DailyFreeLimit();
}

/// <summary>The two limits of a streamed attempt: the whole answer, and its first token.</summary>
internal sealed class StreamLimits : IDisposable
{
    private readonly CancellationTokenSource _total;
    private readonly CancellationTokenSource _firstToken;
    private readonly CancellationTokenSource _linked;

    /// <param name="firstTokenSeconds">0 = no limit for the first token.</param>
    public StreamLimits(TimeSpan total, int firstTokenSeconds, TimeProvider time, CancellationToken ct)
    {
        _total = new CancellationTokenSource(total);
        _firstToken = firstTokenSeconds > 0
            ? new CancellationTokenSource(TimeSpan.FromSeconds(firstTokenSeconds), time)
            : new CancellationTokenSource();
        _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _total.Token, _firstToken.Token);
    }

    public CancellationToken Token => _linked.Token;

    /// <summary>The attempt was stopped because its first token took too long.</summary>
    public bool NoFirstToken => _firstToken.IsCancellationRequested;

    /// <summary>The model is answering: from here on only the total limit counts.</summary>
    public void TokenArrived() => _firstToken.CancelAfter(Timeout.InfiniteTimeSpan);

    public void Dispose()
    {
        _linked.Dispose();
        _firstToken.Dispose();
        _total.Dispose();
    }
}

/// <summary>Server-sent events, as OpenRouter and Gemini stream an answer: one JSON object per <c>data:</c> line.</summary>
internal static class ServerSentEvents
{
    public static bool IsStream(HttpResponseMessage response) => string.Equals(
        response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

    /// <summary>The payload of each <c>data:</c> line; comments (keep-alives such as <c>: OPENROUTER PROCESSING</c>) are skipped.</summary>
    public static async IAsyncEnumerable<string> DataAsync(
        HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal) && line[5..].Trim() is { Length: > 0 } data)
                yield return data;
        }
    }
}
