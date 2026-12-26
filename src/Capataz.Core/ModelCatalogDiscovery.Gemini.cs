using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the Gemini API.
/// Queries GET /models with the configured API key.
/// </summary>
public sealed class GeminiAdapter : IModelCatalogAdapter
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly IOptions<GeminiOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;

    public string Provider => "gemini";

    public GeminiAdapter(
        IOptions<GeminiOptions> options,
        HttpClient? http = null,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _cache = cache ?? new ModelCatalogCache(time: time);
    }

    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "gemini")
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.Get("gemini");
        if (cached is not null)
            return cached;

        try
        {
            var models = await FetchModelsAsync(ct).ConfigureAwait(false);
            _cache.Set("gemini", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<DiscoveredModel>();
        }
    }

    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default) =>
        await GetProviderModelsAsync("gemini", ct).ConfigureAwait(false);

    Task<IReadOnlyList<DiscoveredModel>> IModelCatalogAdapter.FetchModelsAsync(CancellationToken ct) => FetchModelsAsync(ct);

    /// <summary>Queries Gemini for its model list; throws on missing key, HTTP error or timeout.</summary>
    public async Task<IReadOnlyList<DiscoveredModel>> FetchModelsAsync(CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Gemini API key is not configured.");

        var baseUrl = _options.Value.BaseUrl?.TrimEnd('/') ?? "https://generativelanguage.googleapis.com/v1beta";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DefaultTimeout);
        var token = timeout.Token;

        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/models?key={Uri.EscapeDataString(apiKey)}", token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return ParseModels(body, _options.Value);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Gemini model list request timed out.");
        }
    }

    private string? ResolveApiKey()
    {
        var varName = string.IsNullOrWhiteSpace(_options.Value.ApiKeyVariable)
            ? "GEMINI_API_KEY"
            : _options.Value.ApiKeyVariable.Trim();

        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(varName))
            ? null
            : Environment.GetEnvironmentVariable(varName);
    }

    /// <summary>Parses the Gemini <c>/models</c> payload into discovered models.</summary>
    public static List<DiscoveredModel> ParseModels(string jsonBody, GeminiOptions? options = null)
    {
        var models = new List<DiscoveredModel>();

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("models", out var modelsArray)
                || modelsArray.ValueKind != JsonValueKind.Array)
                return models;

            foreach (var el in modelsArray.EnumerateArray())
            {
                var rawName = GetString(el, "model") ?? GetString(el, "name");
                if (string.IsNullOrWhiteSpace(rawName))
                    continue;

                var modelId = rawName.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                    ? rawName["models/".Length..]
                    : rawName;
                if (string.IsNullOrWhiteSpace(modelId))
                    continue;

                var displayName = GetString(el, "displayName") ?? GetString(el, "name");
                var contextTokens = GetInt(el, "inputTokenLimit") ?? GetInt(el, "context");
                var isFree = GetBool(el, "free") ?? MatchesFreeModel(modelId, options);
                var supportsTools = GetBool(el, "supportsTools") == true
                    || GetBool(el, "tools") == true
                    || HasArrayProperty(el, "tools")
                    || ArrayContains(el, "supportedParameters", "tools");
                var supportsReasoning = GetBool(el, "supportsReasoning") == true
                    || GetBool(el, "reasoning") == true
                    || GetBool(el, "thinking") == true
                    || HasArrayProperty(el, "reasoning")
                    || ArrayContains(el, "supportedParameters", "reasoning")
                    || ArrayContains(el, "supportedParameters", "thinking");
                var acceptsImages = GetBool(el, "supportsVision") == true
                    || ArrayContains(el, "supportedParameters", "images")
                    || ArrayContains(el, "inputModalities", "image");

                models.Add(new DiscoveredModel
                {
                    Provider = "gemini",
                    Model = modelId,
                    Name = displayName,
                    ContextTokens = contextTokens,
                    AcceptsImages = acceptsImages,
                    IsFree = isFree,
                    SupportsTools = supportsTools,
                    SupportsReasoning = supportsReasoning,
                    InputPerMillion = isFree ? 0m : null,
                    OutputPerMillion = isFree ? 0m : null,
                });
            }
        }
        catch (JsonException)
        {
            // Malformed response; return what we have
        }

        return models;
    }

    private static bool MatchesFreeModel(string modelId, GeminiOptions? options)
    {
        if (options is null)
            return false;
        foreach (var free in options.FreeModels)
        {
            if (!string.IsNullOrWhiteSpace(free)
                && modelId.StartsWith(free.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static bool? GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : null;

    private static bool HasArrayProperty(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array;

    private static bool ArrayContains(JsonElement el, string name, string value)
    {
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && string.Equals(item.GetString(), value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
