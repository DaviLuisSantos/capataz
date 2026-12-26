using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the OpenRouter API.
/// Queries GET /api/v1/models to list available models.
/// </summary>
public sealed class OpenRouterAdapter : IModelCatalogDiscovery
{
    private readonly IOptions<OpenRouterOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;
    private readonly TimeProvider _time;

    /// <summary>The endpoint used to list models from OpenRouter.</summary>
    private const string ModelsEndpoint = "/api/v1/models";

    public OpenRouterAdapter(
        IOptions<OpenRouterOptions> options,
        HttpClient? http = null,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _cache = cache ?? new ModelCatalogCache();
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "openrouter")
            return System.Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return System.Array.Empty<DiscoveredModel>();

        var apiKey = ResolveApiKey(_options.Value);
        if (string.IsNullOrWhiteSpace(apiKey))
            return System.Array.Empty<DiscoveredModel>();

        // Check cache first
        var cached = _cache.Get("openrouter");
        if (cached is not null)
            return cached;

        try
        {
            var baseUrl = _options.Value.BaseUrl?.TrimEnd('/') ?? "https://openrouter.ai/api/v1";
            var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{ModelsEndpoint}");
            req.Headers.Add("Authorization", $"Bearer {apiKey}");
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "Capataz");
            req.Headers.TryAddWithoutValidation("X-Title", "Capataz");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                // Models endpoint may not be available; return empty rather than fail
                _cache.Set("openrouter", System.Array.Empty<DiscoveredModel>());
                return System.Array.Empty<DiscoveredModel>();
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var models = ParseModels(body, _options.Value);

            // Cache the result
            _cache.Set("openrouter", models);

            return models;
        }
        catch (Exception)
        {
            _cache.Set("openrouter", System.Array.Empty<DiscoveredModel>());
            return System.Array.Empty<DiscoveredModel>();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        // Discover from all configured providers - OpenRouter is the primary one
        var all = new System.Collections.Generic.List<DiscoveredModel>();

        // Add OpenRouter models
        var orModels = await GetProviderModelsAsync("openrouter", ct).ConfigureAwait(false);
        all.AddRange(orModels);

        return all;
    }

    private static string? ResolveApiKey(OpenRouterOptions options)
    {
        var varName = string.IsNullOrWhiteSpace(options.ApiKeyVariable)
            ? "OPENROUTER_API_KEY"
            : options.ApiKeyVariable.Trim();

        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(varName))
            ? null
            : Environment.GetEnvironmentVariable(varName);
    }

    private static List<DiscoveredModel> ParseModels(string jsonBody, OpenRouterOptions options)
    {
        var models = new System.Collections.Generic.List<DiscoveredModel>();

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var dataArray)
                || dataArray.ValueKind != JsonValueKind.Array)
                return models;

            foreach (var el in dataArray.EnumerateArray())
            {
                var modelId = el.TryGetProperty("id", out var id) ? id.GetString() : null;
                if (string.IsNullOrWhiteSpace(modelId))
                    continue;

                // Extract capability hints from the model info
                var name = el.TryGetProperty("name", out var n) ? n.GetString() : null;
                var maxTokens = el.TryGetProperty("context", out var ct) && ct.ValueKind == JsonValueKind.Number
                    ? ct.GetInt32()
                    : (int?)null;
                var isFree = el.TryGetProperty("free", out var free) && free.GetBoolean();

                // Detect capability hints from provider metadata
                var supportsTools = el.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array;
                var supportsReasoning = el.TryGetProperty("reasoning", out var reasoning)
                    && (reasoning.ValueKind == JsonValueKind.Object || reasoning.GetBoolean());

                // OpenRouter model IDs often follow provider/model patterns
                // e.g. "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free"
                var isFreeTier = isFree || modelId.EndsWith(":free", StringComparison.OrdinalIgnoreCase);

                var model = new DiscoveredModel
                {
                    Provider = "openrouter",
                    Model = modelId,
                    Name = name,
                    ContextTokens = maxTokens,
                    AcceptsImages = modelId.Contains("vision") || modelId.Contains("multimodal"),
                    IsFree = isFreeTier,
                    SupportsTools = supportsTools,
                    SupportsReasoning = supportsReasoning,
                    // Pricing info from OpenRouter is complex; use defaults
                    InputPerMillion = isFreeTier ? 0m : null,
                    OutputPerMillion = isFreeTier ? 0m : null,
                };

                models.Add(model);
            }
        }
        catch (JsonException)
        {
            // Malformed response; return what we have
        }

        return models;
    }
}