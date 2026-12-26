using System;
using System.Collections.Generic;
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
public sealed class OllamaAdapter : IModelCatalogAdapter
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly IOptions<OllamaOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;

    public string Provider => "ollama";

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

    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "ollama")
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.Get("ollama");
        if (cached is not null)
            return cached;

        try
        {
            var models = await FetchModelsAsync(ct).ConfigureAwait(false);
            _cache.Set("ollama", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<DiscoveredModel>();
        }
    }

    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default) =>
        await GetProviderModelsAsync("ollama", ct).ConfigureAwait(false);

    Task<IReadOnlyList<DiscoveredModel>> IModelCatalogAdapter.FetchModelsAsync(CancellationToken ct) => FetchModelsAsync(ct);

    /// <summary>Queries Ollama for its model list; throws on HTTP error or timeout.</summary>
    public async Task<IReadOnlyList<DiscoveredModel>> FetchModelsAsync(CancellationToken ct = default)
    {
        var baseUrl = _options.Value.BaseUrl?.TrimEnd('/') ?? "http://127.0.0.1:11434";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DefaultTimeout);
        var token = timeout.Token;

        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/api/tags", token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return ParseModels(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Ollama model list request timed out.");
        }
    }

    /// <summary>Parses the Ollama <c>/api/tags</c> payload into discovered models.</summary>
    public static List<DiscoveredModel> ParseModels(string jsonBody)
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
                var name = GetString(el, "name");
                var modelName = GetString(el, "model") ?? name;
                if (string.IsNullOrWhiteSpace(modelName))
                    continue;

                var supportsTools = GetBool(el, "tools") == true
                    || GetBool(el, "supportsTools") == true
                    || HasArrayProperty(el, "tools")
                    || ArrayContains(el, "capabilities", "tools");
                var supportsReasoning = GetBool(el, "reasoning") == true
                    || GetBool(el, "thinking") == true
                    || GetBool(el, "supportsReasoning") == true
                    || HasArrayProperty(el, "reasoning")
                    || ArrayContains(el, "capabilities", "thinking")
                    || ArrayContains(el, "capabilities", "reasoning");

                models.Add(new DiscoveredModel
                {
                    Provider = "ollama",
                    Model = modelName,
                    Name = name,
                    ContextTokens = GetInt(el, "context_length") ?? GetInt(el, "context"),
                    IsFree = true,
                    SupportsTools = supportsTools,
                    SupportsReasoning = supportsReasoning,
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

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static bool? GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : null;

    private static bool HasArrayProperty(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array;

    private static bool ArrayContains(JsonElement el, string name, string value)
    {
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && string.Equals(item.GetString(), value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
