using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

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
}

/// <summary>
/// Caching wrapper that avoids re-querying providers on every discovery call.
/// </summary>
public sealed class ModelCatalogCache
{
    private readonly TimeSpan _cacheDuration;
    private readonly Dictionary<string, IReadOnlyList<DiscoveredModel>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ModelCatalogCache(TimeSpan? cacheDuration = null)
    {
        _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(30);
    }

    /// <summary>
    /// Get cached models for a provider, or null if not cached or expired.
    /// </summary>
    public IReadOnlyList<DiscoveredModel>? Get(string provider)
    {
        if (_cache.TryGetValue(provider, out var cached))
        {
            return cached;
        }
        return null;
    }

    /// <summary>
    /// Store discovered models in cache.
    /// </summary>
    public void Set(string provider, IReadOnlyList<DiscoveredModel> models)
    {
        _cache[provider] = models;
    }

    /// <summary>
    /// Invalidate cache for a specific provider.
    /// </summary>
    public void Invalidate(string provider)
    {
        _cache.Remove(provider);
    }

    /// <summary>
    /// Clear all cached models.
    /// </summary>
    public void Clear()
    {
        _cache.Clear();
    }
}