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

    /// <summary>The path that lists models, relative to the base URL (which already ends in /api/v1).</summary>
    private const string ModelsEndpoint = "/models";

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
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{ModelsEndpoint}");
            req.Headers.Add("Authorization", $"Bearer {apiKey}");
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "Capataz");
            req.Headers.TryAddWithoutValidation("X-Title", "Capataz");

            var body = await ModelCatalogHttp.ReadBodyAsync(_http, req, _options.Value.TimeoutSeconds, ct).ConfigureAwait(false);
            if (body is null)
            {
                // Models endpoint may not be available; return empty rather than fail
                _cache.Set("openrouter", System.Array.Empty<DiscoveredModel>());
                return System.Array.Empty<DiscoveredModel>();
            }

            var models = ParseModels(body);

            // Cache the result
            _cache.Set("openrouter", models);

            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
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

    /// <summary>
    /// Whether supported_parameters lists the parameter; false when the field is missing, null or not an array.
    /// </summary>
    private static bool SupportsParameter(JsonElement model, string parameter)
    {
        if (!model.TryGetProperty("supported_parameters", out var parameters)
            || parameters.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in parameters.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.ValueEquals(parameter))
                return true;
        }

        return false;
    }

    private static List<DiscoveredModel> ParseModels(string jsonBody)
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
                if (el.ValueKind != JsonValueKind.Object)
                    continue;

                var modelId = ModelCatalogHttp.Text(el, "id");
                if (string.IsNullOrWhiteSpace(modelId))
                    continue;

                var name = ModelCatalogHttp.Text(el, "name");
                var maxTokens = ModelCatalogHttp.Integer(el, "context");
                var isFree = ModelCatalogHttp.IsTrue(el, "free");

                var supportsTools = SupportsParameter(el, "tools");
                var supportsReasoning = SupportsParameter(el, "reasoning") || SupportsParameter(el, "include_reasoning");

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