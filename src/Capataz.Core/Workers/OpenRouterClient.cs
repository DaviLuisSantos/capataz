using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Api;
using Capataz.Core.Budget;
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
    Task<OpenRouterResponse> ChatAsync(string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null);
}

/// <summary>OpenRouter chat completions client, failing over through the configured (free) models.</summary>
public sealed partial class OpenRouterClient(
    IOptions<CapatazOptions> options,
    HttpClient? http = null,
    TimeProvider? time = null,
    Func<string, string?>? environment = null,
    IFreeQuotaTracker? freeQuota = null) : IOpenRouterClient
{
    private const string FallbackModel = "openrouter/free";
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;

    /// <summary>Timestamps of the requests sent inside the current window, oldest first.</summary>
    private readonly Queue<long> _sent = new();

    /// <param name="DailyFreeLimit">The account's daily allowance of free models is used up (<c>free-models-per-day</c>).</param>
    private sealed record Attempt(string? Content, TokenUsage? Tokens, string? Model, string? Error, bool TryNext, bool DailyFreeLimit = false, int? StatusCode = null);

    public bool IsEnabled => options.Value.OpenRouter.Enabled && ResolveApiKey() is not null;

    public string Model => Candidates(null)[0];

    public async Task<OpenRouterResponse> ChatAsync(
        string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null)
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

        JsonElement? schema = null;
        if (!string.IsNullOrWhiteSpace(jsonSchema))
        {
            try
            {
                using var schemaDoc = JsonDocument.Parse(jsonSchema);
                schema = schemaDoc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                return Failure($"openrouter received an invalid JSON schema: {ex.Message}", null, started);
            }
        }

        string? lastModel = null;
        string? lastError = null;
        // The daily allowance of free models belongs to the account: once it is used up, every other free model and
        // the free router answer the same 429, so only a paid model of the list is still worth a request.
        var freeUsedUp = false;
        var candidates = Candidates(model).ToList();

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (freeUsedUp && OpenRouterLimits.IsFreeModel(candidate))
                continue;

            // Per-model gate: a cooled-down/exhausted free model is skipped, the
            // next candidate (possibly another free model) is still tried. A
            // provider-wide daily exhaustion blocks every free model via the
            // tracker, while a paid candidate is not gated here.
            if (freeQuota is not null && OpenRouterLimits.IsFreeModel(candidate))
            {
                var gate = freeQuota.CanAccept("openrouter", candidate);
                if (!gate.Allowed)
                {
                    lastError = gate.Reason ?? "openrouter free quota exhausted";
                    lastModel = candidate;
                    if (gate.RetryAt is { } retry && retry > DateTimeOffset.UtcNow.AddHours(1))
                        freeUsedUp = true;
                    continue;
                }
            }

            var remaining = total - _time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return Failure($"openrouter timed out after {(int)total.TotalSeconds}s", lastModel, started);

            if (!TryTakeSlot(o.MaxRequestsPerMinute))
                return Failure(
                    $"openrouter limit of {o.MaxRequestsPerMinute} requests per minute reached",
                    lastModel, started, exhausted: true);

            lastModel = candidate;
            var attempt = await SendAsync(
                $"{baseUrl}/chat/completions", apiKey, candidate, prompt, schema,
                remaining < perAttempt ? remaining : perAttempt, ct).ConfigureAwait(false);

            // Every free-model attempt counts toward the account's daily allowance, including 429s.
            if (freeQuota is not null && OpenRouterLimits.IsFreeModel(candidate))
                freeQuota.RecordAttempt("openrouter", candidate, attempt.Tokens?.InputTokens ?? 0,
                    rateLimited: attempt.StatusCode == 429,
                    dailyExhausted: attempt.DailyFreeLimit,
                    cooldownSeconds: attempt.StatusCode == 429 && !attempt.DailyFreeLimit ? 60 : null);

            if (attempt.Error is null)
                return new OpenRouterResponse(
                    attempt.Content, attempt.Tokens, ElapsedMs(started), attempt.Model ?? candidate, null, false);

            if (!attempt.TryNext)
                return Failure(attempt.Error, candidate, started);

            lastError = attempt.Error;
            freeUsedUp |= attempt.DailyFreeLimit && OpenRouterLimits.IsFreeModel(candidate);
        }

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
        string endpoint, string apiKey, string model, string prompt, JsonElement? schema,
        TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = new[] { new { role = "user", content = prompt } },
            };

            if (schema is { } s)
            {
                payload["response_format"] = new
                {
                    type = "json_schema",
                    json_schema = new { name = "out", strict = true, schema = s },
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("Authorization", $"Bearer {apiKey}");
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "Capataz");
            req.Headers.TryAddWithoutValidation("X-Title", "Capataz");

            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
                return ParseResponse(body, model);

            var status = (int)resp.StatusCode;
            return new Attempt(null, null, null, $"openrouter HTTP {status} ({model}): {Clip(body)}",
                IsUnavailable(status, body), OpenRouterLimits.SaysDailyFreeLimit(body), status);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed($"openrouter timed out after {(int)timeout.TotalSeconds}s ({model})", tryNext: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Failed($"openrouter failed ({model}): {ex.Message}", tryNext: ex is HttpRequestException or IOException);
        }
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

            var content = ExtractContent(root);
            if (string.IsNullOrWhiteSpace(content))
                return Failed($"openrouter returned empty content ({model})", tryNext: true);

            return new Attempt(content, ExtractTokens(root), Clean(GetString(root, "model")), null, false);
        }
        catch (JsonException)
        {
            return Failed($"openrouter returned unreadable JSON ({model})", tryNext: true);
        }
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

    private static bool IsUnavailable(int status, string body) =>
        status is 404 or 429 or >= 500 || body.Contains("No endpoints", StringComparison.OrdinalIgnoreCase);

    private bool TryTakeSlot(int limit)
    {
        if (limit <= 0)
            return true;

        lock (_sent)
        {
            while (_sent.Count > 0 && _time.GetElapsedTime(_sent.Peek()) >= RateWindow)
                _sent.Dequeue();

            if (_sent.Count >= limit)
                return false;

            _sent.Enqueue(_time.GetTimestamp());
            return true;
        }
    }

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

    private static string Clip(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length > 300 ? t[..300] + "..." : t;
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}

/// <summary>The limits of OpenRouter's free models, shared by its client and the OpenCode worker.</summary>
public static partial class OpenRouterLimits
{
    /// <summary>A free model: a <c>:free</c> variant or the free router <c>openrouter/free</c>, with or without a prefix.</summary>
    public static bool IsFreeModel(string? model) => Routing.UnifiedRouteSelector.IsFreeModel(model);

    /// <summary>
    /// Whether an error says the account's daily allowance of free models is used up (<c>free-models-per-day</c>). It
    /// counts every free model together, unlike a per-minute limit or one model rate limited upstream.
    /// </summary>
    public static bool SaysDailyFreeLimit(string? text) => text is not null && DailyFreeLimit().IsMatch(text);

    [GeneratedRegex(@"free-models-per-day", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DailyFreeLimit();
}
