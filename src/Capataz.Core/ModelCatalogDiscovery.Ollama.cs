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

    public OllamaAdapter(
        IOptions<OllamaOptions> options,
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
        if (!string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.GetEntry("ollama");
        if (!refresh && cached is { Stale: false })
            return cached.Models;

        try
        {
            var baseUrl = (_options.Value.BaseUrl ?? "http://127.0.0.1:11434").TrimEnd('/');
            using var resp = await _http.GetAsync($"{baseUrl}/api/tags", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return cached?.Models ?? Array.Empty<DiscoveredModel>();

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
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
        return await GetProviderModelsAsync("ollama", refresh, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public bool IsProviderEnabled(string provider) =>
        string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase) && _options.Value.Enabled;

    /// <inheritdoc />
    public ModelCatalogCacheStatus GetCacheStatus(string provider) =>
        IsProviderEnabled(provider)
            ? _cache.GetStatus("ollama")
            : new ModelCatalogCacheStatus(false, false, null);

    private static List<DiscoveredModel> ParseModels(string jsonBody)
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

                var name = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var modelName = el.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : name;

                var capabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (el.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var capability in caps.EnumerateArray())
                    {
                        if (capability.ValueKind == JsonValueKind.String && capability.GetString() is { } value)
                            capabilities.Add(value);
                    }
                }

                models.Add(new DiscoveredModel
                {
                    Provider = "ollama",
                    Model = string.IsNullOrWhiteSpace(modelName) ? name : modelName,
                    Name = name,
                    IsFree = true,  // Local models are free
                    SupportsTools = capabilities.Contains("tools") || capabilities.Contains("tool"),
                    SupportsReasoning = capabilities.Contains("thinking") || capabilities.Contains("reasoning"),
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
