using System;
using System.Collections.Concurrent;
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

/// <summary>HTTP and JSON helpers shared by the catalog adapters.</summary>
internal static class ModelCatalogHttp
{
    /// <summary>
    /// Sends the request and returns the response body, or null when the status is not a success.
    /// The call is cancelled after <paramref name="timeoutSeconds"/> (0 or less = no limit), since the shared
    /// HttpClient has no timeout of its own.
    /// </summary>
    public static async Task<string?> ReadBodyAsync(
        HttpClient http, HttpRequestMessage request, int timeoutSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutSeconds > 0)
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false)
            : null;
    }

    /// <summary>The string property of a JSON object, or null when it is missing or not a string.</summary>
    public static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The integer property of a JSON object, or null when it is missing or not an Int32.</summary>
    public static int? Integer(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    /// <summary>Whether the property of a JSON object is the literal true.</summary>
    public static bool IsTrue(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>
/// Caching wrapper that avoids re-querying providers on every discovery call.
/// Safe for concurrent use: the adapters of a service share one instance.
/// </summary>
public sealed class ModelCatalogCache
{
    private readonly TimeSpan _cacheDuration;
    private readonly ConcurrentDictionary<string, IReadOnlyList<DiscoveredModel>> _cache = new(StringComparer.OrdinalIgnoreCase);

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
        _cache.TryRemove(provider, out _);
    }

    /// <summary>
    /// Clear all cached models.
    /// </summary>
    public void Clear()
    {
        _cache.Clear();
    }
}