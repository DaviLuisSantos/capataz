using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the Gemini API.
/// Queries GET /models to list models.
/// </summary>
public sealed class GeminiAdapter : IModelCatalogDiscovery
{
    private readonly IOptions<GeminiOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;
    private readonly TimeProvider _time;

    public GeminiAdapter(
        IOptions<GeminiOptions> options,
        HttpClient? http = null,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _cache = cache ?? new ModelCatalogCache();
        _time = time ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "gemini")
            return System.Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return System.Array.Empty<DiscoveredModel>();

        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return System.Array.Empty<DiscoveredModel>();

        // Check cache first
        var cached = _cache.Get("gemini");
        if (cached is not null)
            return cached;

        try
        {
            var baseUrl = _options.Value.BaseUrl?.TrimEnd('/') ?? "https://generativelanguage.googleapis.com/v1beta";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
            req.Headers.Add("x-goog-api-key", apiKey);

            var body = await ModelCatalogHttp.ReadBodyAsync(_http, req, _options.Value.TimeoutSeconds, ct).ConfigureAwait(false);
            if (body is null)
            {
                _cache.Set("gemini", System.Array.Empty<DiscoveredModel>());
                return System.Array.Empty<DiscoveredModel>();
            }

            var models = ParseModels(body);

            _cache.Set("gemini", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _cache.Set("gemini", System.Array.Empty<DiscoveredModel>());
            return System.Array.Empty<DiscoveredModel>();
        }
    }

    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        var all = new System.Collections.Generic.List<DiscoveredModel>();

        var geminiModels = await GetProviderModelsAsync("gemini", ct).ConfigureAwait(false);
        all.AddRange(geminiModels);

        return all;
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

    private static List<DiscoveredModel> ParseModels(string jsonBody)
    {
        var models = new System.Collections.Generic.List<DiscoveredModel>();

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

                // The API identifies a model only by its resource name, "models/{id}"; "model" is optional.
                var resourceName = ModelCatalogHttp.Text(el, "name");
                var model = ModelCatalogHttp.Text(el, "model") ?? resourceName;
                if (model is not null && model.StartsWith("models/", StringComparison.Ordinal))
                    model = model["models/".Length..];
                if (string.IsNullOrWhiteSpace(model))
                    continue;

                var name = ModelCatalogHttp.Text(el, "displayName") ?? resourceName;
                var contextTokens = ModelCatalogHttp.Integer(el, "context") ?? ModelCatalogHttp.Integer(el, "inputTokenLimit");
                var isFree = ModelCatalogHttp.IsTrue(el, "free");
                var supportsTools = el.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array;
                var supportsReasoning = ModelCatalogHttp.IsTrue(el, "thinking")
                    || (el.TryGetProperty("reasoning", out var reasoning)
                        && reasoning.ValueKind is JsonValueKind.Object or JsonValueKind.True);

                models.Add(new DiscoveredModel
                {
                    Provider = "gemini",
                    Model = model,
                    Name = name,
                    ContextTokens = contextTokens,
                    AcceptsImages = false,  // Gemini doesn't support images in this API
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
}