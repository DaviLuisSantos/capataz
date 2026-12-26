using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the Gemini REST API.
/// Queries GET /models on the configured API base URL.
/// </summary>
public sealed class GeminiAdapter : IModelCatalogDiscovery
{
    private readonly IOptions<GeminiOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;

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

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default) =>
        GetProviderModelsAsync(provider, refresh: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(
        string? provider, bool refresh, CancellationToken ct = default)
    {
        if (!string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.GetEntry("gemini");
        if (!refresh && cached is { Stale: false })
            return cached.Models;

        try
        {
            var baseUrl = (_options.Value.BaseUrl ?? "https://generativelanguage.googleapis.com/v1beta").TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models?key={Uri.EscapeDataString(apiKey)}");
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return cached?.Models ?? Array.Empty<DiscoveredModel>();

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var models = ParseModels(body, _options.Value);
            _cache.Set("gemini", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return cached?.Models ?? Array.Empty<DiscoveredModel>();
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default) =>
        DiscoverModelsAsync(refresh: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(
        bool refresh, CancellationToken ct = default)
    {
        return await GetProviderModelsAsync("gemini", refresh, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public bool IsProviderEnabled(string provider) =>
        string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase) && _options.Value.Enabled;

    /// <inheritdoc />
    public ModelCatalogCacheStatus GetCacheStatus(string provider) =>
        IsProviderEnabled(provider)
            ? _cache.GetStatus("gemini")
            : new ModelCatalogCacheStatus(false, false, null);

    private string? ResolveApiKey()
    {
        var varName = string.IsNullOrWhiteSpace(_options.Value.ApiKeyVariable)
            ? "GEMINI_API_KEY"
            : _options.Value.ApiKeyVariable.Trim();

        var value = Environment.GetEnvironmentVariable(varName);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static List<DiscoveredModel> ParseModels(string jsonBody, GeminiOptions options)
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
                if (el.ValueKind != JsonValueKind.Object)
                    continue;

                var rawName = ReadString(el, "name") ?? ReadString(el, "model");
                if (string.IsNullOrWhiteSpace(rawName))
                    continue;

                var modelId = rawName.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                    ? rawName["models/".Length..]
                    : rawName;

                var displayName = ReadString(el, "displayName") ?? ReadString(el, "display_name");

                int? contextTokens = ReadInt(el, "inputTokenLimit") ?? ReadInt(el, "context");
                if (contextTokens is null
                    && el.TryGetProperty("inputTokenLimit", out var limit)
                    && limit.ValueKind == JsonValueKind.Number
                    && limit.TryGetInt32(out var limitValue))
                    contextTokens = limitValue;

                var supportsTools = (ReadBool(el, "tools") ?? false)
                    || SupportedMethod(el, "generateContent")
                    || (el.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array);

                var supportsReasoning = (ReadBool(el, "thinking") ?? false)
                    || (el.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.Object)
                    || (el.TryGetProperty("reasoning", out var reasoning)
                        && (reasoning.ValueKind == JsonValueKind.Object || reasoning.ValueKind == JsonValueKind.True))
                    || modelId.Contains("thinking", StringComparison.OrdinalIgnoreCase);

                var isFree = (ReadBool(el, "free") ?? false) || IsFreeModel(modelId, options);

                models.Add(new DiscoveredModel
                {
                    Provider = "gemini",
                    Model = modelId,
                    Name = displayName,
                    ContextTokens = contextTokens,
                    AcceptsImages = modelId.Contains("vision", StringComparison.OrdinalIgnoreCase),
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

    private static bool IsFreeModel(string modelId, GeminiOptions options)
    {
        if (options.FreeModels is null)
            return false;

        foreach (var freeModel in options.FreeModels)
        {
            if (!string.IsNullOrWhiteSpace(freeModel)
                && modelId.StartsWith(freeModel.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool SupportedMethod(JsonElement el, string method)
    {
        if (!el.TryGetProperty("supportedGenerationMethods", out var methods)
            || methods.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in methods.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && string.Equals(item.GetString(), method, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? ReadString(JsonElement el, string property) =>
        el.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? ReadBool(JsonElement el, string property) =>
        el.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static int? ReadInt(JsonElement el, string property)
    {
        if (!el.TryGetProperty(property, out var value))
            return null;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;

        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }
}
