using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from a local Ollama server.
/// Queries GET /api/tags to list available models.
/// </summary>
public sealed class OllamaAdapter : IModelCatalogDiscovery
{
    private readonly IOptions<OllamaOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;
    private readonly TimeProvider _time;

    public OllamaAdapter(
        IOptions<OllamaOptions> options,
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
        if (provider != "ollama")
            return System.Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return System.Array.Empty<DiscoveredModel>();

        // Check cache first
        var cached = _cache.Get("ollama");
        if (cached is not null)
            return cached;

        try
        {
            var baseUrl = _options.Value.BaseUrl?.TrimEnd('/') ?? "http://127.0.0.1:11434";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/tags");

            var body = await ModelCatalogHttp.ReadBodyAsync(_http, req, _options.Value.TimeoutSeconds, ct).ConfigureAwait(false);
            if (body is null)
            {
                _cache.Set("ollama", System.Array.Empty<DiscoveredModel>());
                return System.Array.Empty<DiscoveredModel>();
            }

            var models = ParseModels(body);

            _cache.Set("ollama", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _cache.Set("ollama", System.Array.Empty<DiscoveredModel>());
            return System.Array.Empty<DiscoveredModel>();
        }
    }

    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        var all = new System.Collections.Generic.List<DiscoveredModel>();

        var ollamaModels = await GetProviderModelsAsync("ollama", ct).ConfigureAwait(false);
        all.AddRange(ollamaModels);

        return all;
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
                var name = el.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var modelName = el.TryGetProperty("model", out var m) ? m.GetString() : name;

                models.Add(new DiscoveredModel
                {
                    Provider = "ollama",
                    Model = modelName ?? name,
                    Name = name,
                    IsFree = true,  // Local models are free
                    SupportsTools = false,  // Ollama base API doesn't expose tools info
                    SupportsReasoning = false,  // Ollama base API doesn't expose reasoning info
                    InputPerMillion = 0m,
                    OutputPerMillion = 0m,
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