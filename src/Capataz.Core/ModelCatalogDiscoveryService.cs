using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Main service that orchestrates model catalog discovery across all configured providers.
/// Uses individual adapters (OpenRouter, Gemini, Ollama, OpenCode) to discover available models
/// with their capabilities (context window, vision support, pricing, etc.).
/// </summary>
public sealed class ModelCatalogDiscoveryService : IModelCatalogDiscovery
{
    private readonly OpenRouterAdapter? _openRouterAdapter;
    private readonly GeminiAdapter? _geminiAdapter;
    private readonly OllamaAdapter? _ollamaAdapter;
    private readonly OpenCodeAdapter? _openCodeAdapter;
    private readonly ModelCatalogCache _cache;

    /// <summary>
    /// Initializes a new instance of the ModelCatalogDiscoveryService.
    /// </summary>
    public ModelCatalogDiscoveryService(
        IOptions<OpenRouterOptions>? openRouterOptions,
        IOptions<GeminiOptions>? geminiOptions,
        IOptions<OllamaOptions>? ollamaOptions,
        IOptions<OpenCodeOptions>? openCodeOptions,
        TimeProvider time,
        int cacheDurationMinutes = 30,
        bool includeOpenRouter = true,
        bool includeGemini = true,
        bool includeOllama = true,
        bool includeOpenCode = true,
        int maxModelsPerProvider = 100,
        HttpClient? httpClient = null,
        Func<CancellationToken, Task<string>>? openCodeCliOutput = null)
    {
        var timeProvider = time ?? TimeProvider.System;
        _cache = new ModelCatalogCache(TimeSpan.FromMinutes(cacheDurationMinutes), timeProvider);

        httpClient ??= new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        _openRouterAdapter = includeOpenRouter && openRouterOptions is not null
            ? new OpenRouterAdapter(openRouterOptions, httpClient, _cache, timeProvider)
            : null;

        _geminiAdapter = includeGemini && geminiOptions is not null
            ? new GeminiAdapter(geminiOptions, httpClient, _cache, timeProvider)
            : null;

        _ollamaAdapter = includeOllama && ollamaOptions is not null
            ? new OllamaAdapter(ollamaOptions, httpClient, _cache, timeProvider)
            : null;

        _openCodeAdapter = includeOpenCode && openCodeOptions is not null
            ? new OpenCodeAdapter(openCodeOptions, _cache, timeProvider, openCodeCliOutput)
            : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<DiscoveredModel>? GetCachedModels(string provider) => _cache.Get(provider);

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default) =>
        GetProviderModelsAsync(provider, refresh: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(
        string? provider, bool refresh, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return await DiscoverModelsAsync(refresh, ct).ConfigureAwait(false);

        return provider.Trim().ToLowerInvariant() switch
        {
            "openrouter" => _openRouterAdapter is not null
                ? await _openRouterAdapter.GetProviderModelsAsync("openrouter", refresh, ct).ConfigureAwait(false)
                : Array.Empty<DiscoveredModel>(),
            "gemini" => _geminiAdapter is not null
                ? await _geminiAdapter.GetProviderModelsAsync("gemini", refresh, ct).ConfigureAwait(false)
                : Array.Empty<DiscoveredModel>(),
            "ollama" => _ollamaAdapter is not null
                ? await _ollamaAdapter.GetProviderModelsAsync("ollama", refresh, ct).ConfigureAwait(false)
                : Array.Empty<DiscoveredModel>(),
            "opencode" => _openCodeAdapter is not null
                ? await _openCodeAdapter.GetProviderModelsAsync("opencode", refresh, ct).ConfigureAwait(false)
                : Array.Empty<DiscoveredModel>(),
            _ => Array.Empty<DiscoveredModel>()
        };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default) =>
        DiscoverModelsAsync(refresh: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(
        bool refresh, CancellationToken ct = default)
    {
        var all = new List<DiscoveredModel>();

        if (_openRouterAdapter is not null)
        {
            var orModels = await _openRouterAdapter.DiscoverModelsAsync(refresh, ct).ConfigureAwait(false);
            all.AddRange(orModels);
        }

        if (_geminiAdapter is not null)
        {
            var geminiModels = await _geminiAdapter.DiscoverModelsAsync(refresh, ct).ConfigureAwait(false);
            all.AddRange(geminiModels);
        }

        if (_ollamaAdapter is not null)
        {
            var ollamaModels = await _ollamaAdapter.DiscoverModelsAsync(refresh, ct).ConfigureAwait(false);
            all.AddRange(ollamaModels);
        }

        if (_openCodeAdapter is not null)
        {
            var opencodeModels = await _openCodeAdapter.DiscoverModelsAsync(refresh, ct).ConfigureAwait(false);
            all.AddRange(opencodeModels);
        }

        // Deduplicate by model identifier (provider + model name)
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<DiscoveredModel>();
        foreach (var model in all)
        {
            var key = $"{model.Provider}:{model.Model}";
            if (!seen.Contains(key))
            {
                seen.Add(key);
                deduped.Add(model);
            }
        }

        return deduped;
    }

    /// <inheritdoc />
    public bool IsProviderEnabled(string provider) => string.IsNullOrWhiteSpace(provider)
        ? false
        : provider.Trim().ToLowerInvariant() switch
        {
            "openrouter" => _openRouterAdapter?.IsProviderEnabled("openrouter") == true,
            "gemini" => _geminiAdapter?.IsProviderEnabled("gemini") == true,
            "ollama" => _ollamaAdapter?.IsProviderEnabled("ollama") == true,
            "opencode" => _openCodeAdapter?.IsProviderEnabled("opencode") == true,
            _ => false
        };

    /// <inheritdoc />
    public ModelCatalogCacheStatus GetCacheStatus(string provider) =>
        string.IsNullOrWhiteSpace(provider) || !IsProviderEnabled(provider)
            ? new ModelCatalogCacheStatus(false, false, null)
            : _cache.GetStatus(provider.Trim());
}
