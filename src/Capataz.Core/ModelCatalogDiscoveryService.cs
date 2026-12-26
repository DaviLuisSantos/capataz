using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Main service that orchestrates model catalog discovery across all configured providers.
/// Keeps a thread-safe per-provider cache and uses the adapters (OpenRouter, Gemini, Ollama, OpenCode)
/// or test-provided fetchers to populate it.
/// </summary>
public sealed class ModelCatalogDiscoveryService : IModelCatalogDiscovery
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);
    private static readonly string[] KnownProviders = ["openrouter", "gemini", "ollama", "opencode"];

    private sealed record ProviderState(bool Enabled, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>? Fetch);

    private readonly Dictionary<string, ProviderState> _providers = new(StringComparer.OrdinalIgnoreCase);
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
        int cacheDurationMinutes = 10,
        bool includeOpenRouter = true,
        bool includeGemini = true,
        bool includeOllama = true,
        bool includeOpenCode = true,
        int maxModelsPerProvider = 100,
        TimeProvider? time = null,
        IReadOnlyDictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>? fetchers = null)
    {
        _time = time ?? TimeProvider.System;
        _cache = new ModelCatalogCache(TimeSpan.FromMinutes(cacheDurationMinutes > 0 ? cacheDurationMinutes : 10), _time);

        var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        AddProvider("openrouter", includeOpenRouter && openRouterOptions is not null && openRouterOptions.Value.Enabled,
            openRouterOptions is not null && includeOpenRouter ? new OpenRouterAdapter(openRouterOptions, httpClient, time: _time) : null,
            fetchers);

        AddProvider("gemini", includeGemini && geminiOptions is not null && geminiOptions.Value.Enabled,
            geminiOptions is not null && includeGemini ? new GeminiAdapter(geminiOptions, httpClient, time: _time) : null,
            fetchers);

        AddProvider("ollama", includeOllama && ollamaOptions is not null && ollamaOptions.Value.Enabled,
            ollamaOptions is not null && includeOllama ? new OllamaAdapter(ollamaOptions, httpClient, time: _time) : null,
            fetchers);

        AddProvider("opencode", includeOpenCode && openCodeOptions is not null && openCodeOptions.Value.Enabled,
            openCodeOptions is not null && includeOpenCode ? new OpenCodeAdapter(openCodeOptions, time: _time) : null,
            fetchers);
    }

    private void AddProvider(
        string name,
        bool enabled,
        IModelCatalogAdapter? adapter,
        IReadOnlyDictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>? fetchers)
    {
        Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>? fetch = null;
        if (fetchers is not null && fetchers.TryGetValue(name, out var fake))
            fetch = fake;
        else if (adapter is not null)
            fetch = adapter.FetchModelsAsync;

        _providers[name] = new ProviderState(enabled, fetch);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        var result = await GetProviderCatalogAsync(provider, refresh: false, ct).ConfigureAwait(false);
        return result.Models;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        var result = await GetProviderCatalogAsync(null, refresh: false, ct).ConfigureAwait(false);
        return result.Models;
    }

    /// <inheritdoc />
    public async Task<ModelCatalogResult> GetProviderCatalogAsync(string? provider, bool refresh = false, CancellationToken ct = default)
    {
        if (provider is null)
            return await AggregateAsync(refresh, ct).ConfigureAwait(false);

        if (!_providers.TryGetValue(provider, out var state))
            return new ModelCatalogResult(Array.Empty<DiscoveredModel>(), null, FromCache: false, Stale: false);

        return await GetOneAsync(provider, state, refresh, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ModelCatalogStatus GetProviderStatus(string provider)
    {
        if (!_providers.TryGetValue(provider, out var state))
            return new ModelCatalogStatus(false, false, false, 0, null);

        var entry = _cache.GetEntry(provider);
        if (entry is null)
            return new ModelCatalogStatus(state.Enabled, HasCache: false, Stale: false, ModelCount: 0, FetchedAt: null);

        return new ModelCatalogStatus(
            state.Enabled,
            HasCache: true,
            Stale: _time.GetUtcNow() - entry.FetchedAt > StaleAfter,
            ModelCount: entry.Models.Count,
            FetchedAt: entry.FetchedAt);
    }

    private async Task<ModelCatalogResult> GetOneAsync(
        string provider,
        ProviderState state,
        bool refresh,
        CancellationToken ct)
    {
        if (!state.Enabled || state.Fetch is null)
            return new ModelCatalogResult(Array.Empty<DiscoveredModel>(), null, FromCache: false, Stale: false);

        var entry = _cache.GetEntry(provider);
        if (!refresh && entry is not null && _time.GetUtcNow() - entry.FetchedAt <= StaleAfter)
            return new ModelCatalogResult(entry.Models, entry.FetchedAt, FromCache: true, Stale: false);

        try
        {
            var models = await state.Fetch(ct).ConfigureAwait(false);
            var fetchedAt = _time.GetUtcNow();
            _cache.SetEntry(provider, models, fetchedAt);
            return new ModelCatalogResult(models, fetchedAt, FromCache: false, Stale: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            if (entry is not null)
                return new ModelCatalogResult(entry.Models, entry.FetchedAt, FromCache: true, Stale: true);
            return new ModelCatalogResult(Array.Empty<DiscoveredModel>(), null, FromCache: false, Stale: false);
        }
    }

    private async Task<ModelCatalogResult> AggregateAsync(bool refresh, CancellationToken ct)
    {
        var results = new List<ModelCatalogResult>();
        foreach (var provider in KnownProviders)
        {
            if (!_providers.TryGetValue(provider, out var state) || !state.Enabled)
                continue;
            results.Add(await GetOneAsync(provider, state, refresh, ct).ConfigureAwait(false));
        }

        if (results.Count == 0)
            return new ModelCatalogResult(Array.Empty<DiscoveredModel>(), null, FromCache: false, Stale: false);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var models = new List<DiscoveredModel>();
        foreach (var model in results.SelectMany(r => r.Models))
        {
            if (seen.Add($"{model.Provider}:{model.Model}"))
                models.Add(model);
        }

        var fetchedAt = results.Where(r => r.FetchedAt.HasValue).Select(r => r.FetchedAt!.Value).DefaultIfEmpty().Min();
        DateTimeOffset? oldest = results.Any(r => r.FetchedAt.HasValue) ? fetchedAt : null;

        return new ModelCatalogResult(
            models,
            oldest,
            FromCache: results.All(r => r.FromCache),
            Stale: results.Any(r => r.Stale));
    }
}
