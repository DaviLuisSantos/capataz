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
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the ModelCatalogDiscoveryService.
    /// </summary>
    public ModelCatalogDiscoveryService(
        IOptions<OpenRouterOptions>? openRouterOptions = null,
        IOptions<GeminiOptions>? geminiOptions = null,
        IOptions<OllamaOptions>? ollamaOptions = null,
        IOptions<OpenCodeOptions>? openCodeOptions = null,
        int cacheDurationMinutes = 30,
        bool includeOpenRouter = true,
        bool includeGemini = true,
        bool includeOllama = true,
        bool includeOpenCode = true,
        int maxModelsPerProvider = 100)
    {
        _time = TimeProvider.System;
        _cache = new ModelCatalogCache(TimeSpan.FromMinutes(cacheDurationMinutes));

        var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        _openRouterAdapter = includeOpenRouter && openRouterOptions is not null
            ? new OpenRouterAdapter(openRouterOptions, httpClient, _cache)
            : null;

        _geminiAdapter = includeGemini && geminiOptions is not null
            ? new GeminiAdapter(geminiOptions, httpClient, _cache)
            : null;

        _ollamaAdapter = includeOllama && ollamaOptions is not null
            ? new OllamaAdapter(ollamaOptions, httpClient, _cache)
            : null;

        _openCodeAdapter = includeOpenCode && openCodeOptions is not null
            ? new OpenCodeAdapter(openCodeOptions, _cache)
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        return provider switch
        {
            "openrouter" => _openRouterAdapter is not null
                ? await _openRouterAdapter.GetProviderModelsAsync("openrouter", ct).ConfigureAwait(false)
                : System.Array.Empty<DiscoveredModel>(),
            "gemini" => _geminiAdapter is not null
                ? await _geminiAdapter.GetProviderModelsAsync("gemini", ct).ConfigureAwait(false)
                : System.Array.Empty<DiscoveredModel>(),
            "ollama" => _ollamaAdapter is not null
                ? await _ollamaAdapter.GetProviderModelsAsync("ollama", ct).ConfigureAwait(false)
                : System.Array.Empty<DiscoveredModel>(),
            "opencode" => _openCodeAdapter is not null
                ? await _openCodeAdapter.GetProviderModelsAsync("opencode", ct).ConfigureAwait(false)
                : System.Array.Empty<DiscoveredModel>(),
            _ => System.Array.Empty<DiscoveredModel>()
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        var all = new List<DiscoveredModel>();

        // Discover from enabled providers in order
        if (_openRouterAdapter is not null)
        {
            var orModels = await _openRouterAdapter.DiscoverModelsAsync(ct).ConfigureAwait(false);
            all.AddRange(orModels);
        }

        if (_geminiAdapter is not null)
        {
            var geminiModels = await _geminiAdapter.DiscoverModelsAsync(ct).ConfigureAwait(false);
            all.AddRange(geminiModels);
        }

        if (_ollamaAdapter is not null)
        {
            var ollamaModels = await _ollamaAdapter.DiscoverModelsAsync(ct).ConfigureAwait(false);
            all.AddRange(ollamaModels);
        }

        if (_openCodeAdapter is not null)
        {
            var opencodeModels = await _openCodeAdapter.DiscoverModelsAsync(ct).ConfigureAwait(false);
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
}