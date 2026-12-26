using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the OpenRouter API.
/// Queries GET /models on the configured API base URL to list available models.
/// </summary>
public sealed class OpenRouterAdapter : IModelCatalogDiscovery
{
    private readonly IOptions<OpenRouterOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;

    public OpenRouterAdapter(
        IOptions<OpenRouterOptions> options,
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
        if (!string.Equals(provider, "openrouter", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var apiKey = ResolveApiKey(_options.Value);
        if (string.IsNullOrWhiteSpace(apiKey))
            return Array.Empty<DiscoveredModel>();

        // A fresh cache entry answers the call unless the caller asked to refresh.
        var cached = _cache.GetEntry("openrouter");
        if (!refresh && cached is { Stale: false })
            return cached.Models;

        try
        {
            var baseUrl = (_options.Value.BaseUrl ?? "https://openrouter.ai/api/v1").TrimEnd('/');
            var url = baseUrl.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase)
                ? $"{baseUrl}/models"
                : $"{baseUrl}/api/v1/models";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "Capataz");
            req.Headers.TryAddWithoutValidation("X-Title", "Capataz");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return cached?.Models ?? Array.Empty<DiscoveredModel>();

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var models = ParseModels(body);
            _cache.Set("openrouter", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A failed fetch keeps stale cached data available instead of replacing it.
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
        return await GetProviderModelsAsync("openrouter", refresh, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public bool IsProviderEnabled(string provider) =>
        string.Equals(provider, "openrouter", StringComparison.OrdinalIgnoreCase) && _options.Value.Enabled;

    /// <inheritdoc />
    public ModelCatalogCacheStatus GetCacheStatus(string provider) =>
        IsProviderEnabled(provider)
            ? _cache.GetStatus("openrouter")
            : new ModelCatalogCacheStatus(false, false, null);

    private static string? ResolveApiKey(OpenRouterOptions options)
    {
        var varName = string.IsNullOrWhiteSpace(options.ApiKeyVariable)
            ? "OPENROUTER_API_KEY"
            : options.ApiKeyVariable.Trim();

        var value = Environment.GetEnvironmentVariable(varName);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static List<DiscoveredModel> ParseModels(string jsonBody)
    {
        var models = new List<DiscoveredModel>();

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var dataArray)
                || dataArray.ValueKind != JsonValueKind.Array)
                return models;

            foreach (var el in dataArray.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                    continue;

                var modelId = ReadString(el, "id");
                if (string.IsNullOrWhiteSpace(modelId))
                    continue;

                var name = ReadString(el, "name");
                var maxTokens = ReadInt(el, "context_length") ?? ReadInt(el, "context");

                var supportedParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (el.TryGetProperty("supported_parameters", out var parametersElement)
                    && parametersElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var parameter in parametersElement.EnumerateArray())
                    {
                        var value = parameter.ValueKind == JsonValueKind.String ? parameter.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(value))
                            supportedParameters.Add(value);
                    }
                }

                var supportsTools = supportedParameters.Contains("tools")
                    || (el.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array);
                var supportsReasoning = supportedParameters.Contains("reasoning")
                    || (el.TryGetProperty("reasoning", out var reasoning)
                        && (reasoning.ValueKind == JsonValueKind.Object
                            || (reasoning.ValueKind == JsonValueKind.True)));

                decimal? inputPerMillion = null;
                decimal? outputPerMillion = null;
                var hasZeroPricing = false;
                if (el.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object)
                {
                    inputPerMillion = ParsePricePerMillion(pricing, "prompt");
                    outputPerMillion = ParsePricePerMillion(pricing, "completion");
                    hasZeroPricing = inputPerMillion == 0m && outputPerMillion == 0m;
                }

                var isFreeTier = (ReadBool(el, "free") ?? false)
                    || modelId.EndsWith(":free", StringComparison.OrdinalIgnoreCase)
                    || hasZeroPricing;

                var acceptsImages = modelId.Contains("vision", StringComparison.OrdinalIgnoreCase)
                    || modelId.Contains("multimodal", StringComparison.OrdinalIgnoreCase)
                    || HasInputModality(el, "image");

                models.Add(new DiscoveredModel
                {
                    Provider = "openrouter",
                    Model = modelId,
                    Name = name,
                    ContextTokens = maxTokens,
                    AcceptsImages = acceptsImages,
                    IsFree = isFreeTier,
                    SupportsTools = supportsTools,
                    SupportsReasoning = supportsReasoning,
                    InputPerMillion = isFreeTier ? 0m : inputPerMillion,
                    OutputPerMillion = isFreeTier ? 0m : outputPerMillion,
                });
            }
        }
        catch (JsonException)
        {
            // Malformed response; return what we have
        }

        return models;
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
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    private static decimal? ParsePricePerMillion(JsonElement pricing, string property)
    {
        if (!pricing.TryGetProperty(property, out var value))
            return null;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number * 1_000_000m;

        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed * 1_000_000m;

        return null;
    }

    private static bool HasInputModality(JsonElement el, string modality)
    {
        if (!el.TryGetProperty("architecture", out var architecture)
            || architecture.ValueKind != JsonValueKind.Object
            || !architecture.TryGetProperty("input_modalities", out var modalities)
            || modalities.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in modalities.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && string.Equals(item.GetString(), modality, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
