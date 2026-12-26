using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the OpenRouter API.
/// Queries GET /models to list available models.
/// </summary>
public sealed class OpenRouterAdapter : IModelCatalogAdapter
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly IOptions<OpenRouterOptions> _options;
    private readonly HttpClient _http;
    private readonly ModelCatalogCache _cache;

    /// <summary>The endpoint used to list models from OpenRouter.</summary>
    private const string ModelsEndpoint = "/models";

    public string Provider => "openrouter";

    public OpenRouterAdapter(
        IOptions<OpenRouterOptions> options,
        HttpClient? http = null,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _cache = cache ?? new ModelCatalogCache(time: time);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "openrouter")
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.Get("openrouter");
        if (cached is not null)
            return cached;

        try
        {
            var models = await FetchModelsAsync(ct).ConfigureAwait(false);
            _cache.Set("openrouter", models);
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

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default) =>
        await GetProviderModelsAsync("openrouter", ct).ConfigureAwait(false);

    Task<IReadOnlyList<DiscoveredModel>> IModelCatalogAdapter.FetchModelsAsync(CancellationToken ct) => FetchModelsAsync(ct);

    /// <summary>Queries OpenRouter for its model list; throws on missing key, HTTP error or timeout.</summary>
    public async Task<IReadOnlyList<DiscoveredModel>> FetchModelsAsync(CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey(_options.Value);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OpenRouter API key is not configured.");

        var baseUrl = _options.Value.BaseUrl?.TrimEnd('/') ?? "https://openrouter.ai/api/v1";
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{ModelsEndpoint}");
        req.Headers.Add("Authorization", $"Bearer {apiKey}");
        req.Headers.TryAddWithoutValidation("HTTP-Referer", "Capataz");
        req.Headers.TryAddWithoutValidation("X-Title", "Capataz");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DefaultTimeout);
        var token = timeout.Token;

        try
        {
            using var resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return ParseModels(body, _options.Value);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("OpenRouter model list request timed out.");
        }
    }

    private static string? ResolveApiKey(OpenRouterOptions options)
    {
        var varName = string.IsNullOrWhiteSpace(options.ApiKeyVariable)
            ? "OPENROUTER_API_KEY"
            : options.ApiKeyVariable.Trim();

        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(varName))
            ? null
            : Environment.GetEnvironmentVariable(varName);
    }

    /// <summary>Parses the OpenRouter <c>/models</c> payload into discovered models.</summary>
    public static List<DiscoveredModel> ParseModels(string jsonBody, OpenRouterOptions? options = null)
    {
        var models = new List<DiscoveredModel>();

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var dataArray)
                || dataArray.ValueKind != JsonValueKind.Array)
                return models;

            foreach (var el in dataArray.EnumerateArray())
            {
                var modelId = GetString(el, "id");
                if (string.IsNullOrWhiteSpace(modelId))
                    continue;

                var name = GetString(el, "name");
                var contextTokens = GetInt(el, "context_length") ?? GetInt(el, "context");
                var supportsTools = HasSupportedParameter(el, "tools")
                    || GetBool(el, "tools") == true
                    || HasArrayProperty(el, "tools");
                var supportsReasoning = HasSupportedParameter(el, "reasoning")
                    || HasSupportedParameter(el, "include_reasoning")
                    || HasSupportedParameter(el, "reasoning_effort")
                    || GetBool(el, "reasoning") == true
                    || GetBool(el, "supportsReasoning") == true
                    || HasArrayProperty(el, "reasoning");

                var inputPrice = GetPricingPerMillion(el, "prompt");
                var outputPrice = GetPricingPerMillion(el, "completion");
                var zeroPriced = inputPrice == 0m && outputPrice == 0m;
                var isFree = (GetBool(el, "free") ?? false)
                    || modelId.EndsWith(":free", StringComparison.OrdinalIgnoreCase)
                    || zeroPriced;

                var acceptsImages = ModelAcceptsImages(el, modelId);

                models.Add(new DiscoveredModel
                {
                    Provider = "openrouter",
                    Model = modelId,
                    Name = name,
                    ContextTokens = contextTokens,
                    AcceptsImages = acceptsImages,
                    IsFree = isFree,
                    SupportsTools = supportsTools,
                    SupportsReasoning = supportsReasoning,
                    InputPerMillion = isFree ? 0m : inputPrice,
                    OutputPerMillion = isFree ? 0m : outputPrice,
                });
            }
        }
        catch (JsonException)
        {
            // Malformed response; return what we have
        }

        return models;
    }

    private static bool ModelAcceptsImages(JsonElement el, string modelId)
    {
        if (el.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object
            && arch.TryGetProperty("input_modalities", out var modalities) && modalities.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in modalities.EnumerateArray())
            {
                if (m.ValueKind == JsonValueKind.String
                    && string.Equals(m.GetString(), "image", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return modelId.Contains("vision", StringComparison.OrdinalIgnoreCase)
            || modelId.Contains("multimodal", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasSupportedParameter(JsonElement el, string parameter)
    {
        if (!el.TryGetProperty("supported_parameters", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && string.Equals(item.GetString(), parameter, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static decimal? GetPricingPerMillion(JsonElement el, string key)
    {
        if (!el.TryGetProperty("pricing", out var pricing) || pricing.ValueKind != JsonValueKind.Object)
            return null;
        if (!pricing.TryGetProperty(key, out var value))
            return null;

        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        if (text is null || !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var perToken))
            return null;
        return perToken * 1_000_000m;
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
}
