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

/// <summary>
/// The outcome of reading one provider's catalog (or the aggregate of all enabled providers).
/// </summary>
/// <param name="Models">The models returned; empty when the provider has no catalog yet or never answered.</param>
/// <param name="FetchedAt">When the successful entry was fetched; null when there is no successful entry.</param>
/// <param name="FromCache">True when the models came from an earlier successful fetch.</param>
/// <param name="Stale">True when the cached entry is older than 10 minutes or was returned after a failed fetch.</param>
public sealed record ModelCatalogResult(
    IReadOnlyList<DiscoveredModel> Models,
    DateTimeOffset? FetchedAt,
    bool FromCache,
    bool Stale);

/// <summary>
/// Snapshot of a provider's cached catalog state, read without fetching anything.
/// </summary>
/// <param name="Enabled">The provider's options are present and enabled in this service.</param>
/// <param name="HasCache">A successful entry is held, even if it is empty or expired.</param>
/// <param name="Stale">The held entry is older than 10 minutes.</param>
/// <param name="ModelCount">Number of models in the held entry; 0 when there is none.</param>
/// <param name="FetchedAt">When the held entry was fetched; null when there is none.</param>
public sealed record ModelCatalogStatus(
    bool Enabled,
    bool HasCache,
    bool Stale,
    int ModelCount,
    DateTimeOffset? FetchedAt);

/// <summary>
/// Interface for discovering model catalogs from various AI providers.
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
    /// Get a provider's catalog with its cache state; a null provider aggregates all enabled providers.
    /// With <paramref name="refresh"/> true the provider is queried even when the cache is fresh.
    /// </summary>
    Task<ModelCatalogResult> GetProviderCatalogAsync(string? provider, bool refresh = false, CancellationToken ct = default);

    /// <summary>
    /// Read a provider's cache state without fetching.
    /// </summary>
    ModelCatalogStatus GetProviderStatus(string provider);
}

/// <summary>
/// The fetch side of one provider adapter, used by <see cref="ModelCatalogDiscoveryService"/>.
/// </summary>
internal interface IModelCatalogAdapter
{
    string Provider { get; }
    Task<IReadOnlyList<DiscoveredModel>> FetchModelsAsync(CancellationToken ct);
}

/// <summary>
/// Caching wrapper that avoids re-querying providers on every discovery call.
/// Entries expire after the configured duration; access is thread-safe.
/// </summary>
public sealed class ModelCatalogCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _cacheDuration;
    private readonly TimeProvider _time;

    internal sealed record Entry(IReadOnlyList<DiscoveredModel> Models, DateTimeOffset FetchedAt);

    public ModelCatalogCache(TimeSpan? cacheDuration = null, TimeProvider? time = null)
    {
        _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(10);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Get cached models for a provider, or null if not cached or expired.
    /// </summary>
    public IReadOnlyList<DiscoveredModel>? Get(string provider)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(provider, out var entry)
                && _time.GetUtcNow() - entry.FetchedAt <= _cacheDuration)
                return entry.Models;
            return null;
        }
    }

    /// <summary>
    /// Store discovered models in cache.
    /// </summary>
    public void Set(string provider, IReadOnlyList<DiscoveredModel> models) =>
        SetEntry(provider, models, _time.GetUtcNow());

    /// <summary>
    /// Invalidate cache for a specific provider.
    /// </summary>
    public void Invalidate(string provider)
    {
        lock (_gate)
            _entries.Remove(provider);
    }

    /// <summary>
    /// Clear all cached models.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
            _entries.Clear();
    }

    internal Entry? GetEntry(string provider)
    {
        lock (_gate)
            return _entries.TryGetValue(provider, out var entry) ? entry : null;
    }

    internal void SetEntry(string provider, IReadOnlyList<DiscoveredModel> models, DateTimeOffset fetchedAt)
    {
        lock (_gate)
            _entries[provider] = new Entry(models, fetchedAt);
    }
}
