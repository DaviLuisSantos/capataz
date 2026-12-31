using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Capataz.Core;

/// <summary>A model discovered from a provider catalog.</summary>
public sealed record DiscoveredModel
{
    /// <summary>The provider name (e.g. "openrouter", "gemini", "ollama", "opencode").</summary>
    public string Provider { get; init; } = "";

    /// <summary>The model identifier as known to the provider.</summary>
    public string Model { get; init; } = "";

    /// <summary>The human-readable name of the model, if different from Model.</summary>
    public string? Name { get; init; }

    /// <summary>The model's context window size in tokens.</summary>
    public int? ContextTokens { get; init; }

    /// <summary>Whether the model accepts images (vision).</summary>
    public bool AcceptsImages { get; init; }

    /// <summary>Provider-specific pricing info (input per million tokens).</summary>
    public decimal? InputPerMillion { get; init; }

    /// <summary>Provider-specific pricing info (output per million tokens).</summary>
    public decimal? OutputPerMillion { get; init; }

    /// <summary>Free-tier flag from the provider.</summary>
    public bool IsFree { get; init; }

    /// <summary>Whether the model supports tool use.</summary>
    public bool SupportsTools { get; init; }

    /// <summary>Whether the model supports reasoning capabilities.</summary>
    public bool SupportsReasoning { get; init; }
}

/// <summary>The state of a provider's cache entry.</summary>
public sealed record ModelCatalogCacheStatus(bool HasCache, bool Stale, DateTimeOffset? FetchedAt);

/// <summary>A cache entry together with whether it has expired.</summary>
public sealed record ModelCatalogCacheEntry(IReadOnlyList<DiscoveredModel> Models, DateTimeOffset FetchedAt, bool Stale);

/// <summary>
/// Interface for discovering model catalogs from various AI providers.
/// Each adapter queries the provider's API to list available models
/// with their capabilities (context window, vision support, pricing, etc.).
/// </summary>
public interface IModelCatalogDiscovery
{
    /// <summary>
    /// Discover all models from the configured providers.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default);

    /// <summary>
    /// Get available models from a specific provider.
    /// </summary>
    /// <param name="provider">The provider name ("openrouter", "gemini", "ollama", "opencode").</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default);

    /// <summary>
    /// Discover all models from the configured providers.
    /// </summary>
    /// <param name="refresh">When true, ignore the cache and query the providers again.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(bool refresh, CancellationToken ct = default) =>
        DiscoverModelsAsync(ct);

    /// <summary>
    /// Get available models from a specific provider.
    /// </summary>
    /// <param name="provider">The provider name ("openrouter", "gemini", "ollama", "opencode"); null or empty means all.</param>
    /// <param name="refresh">When true, ignore the cache and query the provider again.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string? provider, bool refresh, CancellationToken ct = default) =>
        GetProviderModelsAsync(provider!, ct);

    /// <summary>Whether the provider is configured and enabled.</summary>
    bool IsProviderEnabled(string provider) => true;

    /// <summary>The cache state for the provider, including whether it is stale.</summary>
    ModelCatalogCacheStatus GetCacheStatus(string provider) => new(false, false, null);

    /// <summary>The models of the provider when they are cached and fresh; null otherwise. Never calls the provider.</summary>
    IReadOnlyList<DiscoveredModel>? GetCachedModels(string provider) => null;
}

/// <summary>
/// Caching wrapper that avoids re-querying providers on every discovery call.
/// </summary>
public sealed class ModelCatalogCache
{
    private readonly TimeSpan _cacheDuration;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, (IReadOnlyList<DiscoveredModel> Models, DateTimeOffset FetchedAt)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public ModelCatalogCache(TimeSpan? cacheDuration = null, TimeProvider? time = null)
    {
        _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(30);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The time a cached entry remains fresh.</summary>
    public TimeSpan Duration => _cacheDuration;

    /// <summary>
    /// Get cached models for a provider, or null if not cached or expired.
    /// </summary>
    public IReadOnlyList<DiscoveredModel>? Get(string provider)
    {
        var entry = GetEntry(provider);
        return entry is { Stale: false } ? entry.Models : null;
    }

    /// <summary>
    /// Get the cache entry for a provider, including expired entries marked as stale.
    /// </summary>
    public ModelCatalogCacheEntry? GetEntry(string provider)
    {
        lock (_lock)
        {
            if (!_cache.TryGetValue(provider, out var cached))
                return null;

            var age = _time.GetUtcNow() - cached.FetchedAt;
            return new ModelCatalogCacheEntry(cached.Models, cached.FetchedAt, age >= _cacheDuration);
        }
    }

    /// <summary>
    /// The cache state for a provider.
    /// </summary>
    public ModelCatalogCacheStatus GetStatus(string provider)
    {
        var entry = GetEntry(provider);
        return entry is null
            ? new ModelCatalogCacheStatus(false, false, null)
            : new ModelCatalogCacheStatus(true, entry.Stale, entry.FetchedAt);
    }

    /// <summary>
    /// Store discovered models in cache.
    /// </summary>
    public void Set(string provider, IReadOnlyList<DiscoveredModel> models)
    {
        lock (_lock)
        {
            _cache[provider] = (models, _time.GetUtcNow());
        }
    }

    /// <summary>
    /// Invalidate cache for a specific provider.
    /// </summary>
    public void Invalidate(string provider)
    {
        lock (_lock)
        {
            _cache.Remove(provider);
        }
    }

    /// <summary>
    /// Clear all cached models.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
        }
    }
}
