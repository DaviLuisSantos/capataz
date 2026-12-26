using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the Gemini API.
/// Queries GET /models/{model}:streamGenerateContent to list models.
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
            var resp = await _http.GetAsync($"{baseUrl}/models", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _cache.Set("gemini", System.Array.Empty<DiscoveredModel>());
                return System.Array.Empty<DiscoveredModel>();
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var models = ParseModels(body);

            _cache.Set("gemini", models);
            return models;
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
                var model = el.GetProperty("model").GetString();
                if (string.IsNullOrWhiteSpace(model))
                    continue;

                var name = el.GetProperty("name").GetString();
                var contextTokens = el.TryGetProperty("context", out var ct) && ct.ValueKind == JsonValueKind.Number
                    ? ct.GetInt32()
                    : (int?)null;
                var isFree = el.TryGetProperty("free", out var free) && free.GetBoolean();
                var supportsTools = el.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array;
                var supportsReasoning = el.TryGetProperty("reasoning", out var reasoning)
                    && (reasoning.ValueKind == JsonValueKind.Object || reasoning.GetBoolean());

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