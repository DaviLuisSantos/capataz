using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Capataz.Core;
using Capataz.Server;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

/// <summary>
/// Tests for ModelCatalogDiscovery: parser logic, cache TTL/refresh, and filter support.
/// All provider responses are local fixtures, so no network or CLI is touched.
/// </summary>
public class ModelCatalogDiscoveryTests : IDisposable
{
    private const string OpenRouterKeyVariable = "CAPATAZ_TEST_OPENROUTER_KEY";
    private const string GeminiKeyVariable = "CAPATAZ_TEST_GEMINI_KEY";

    private const string OpenRouterJson = """
        {
          "data": [
            {
              "id": "openrouter/free-tools",
              "name": "Free Tools",
              "context_length": 8192,
              "pricing": { "prompt": "0", "completion": "0" },
              "supported_parameters": ["tools"]
            },
            {
              "id": "vendor/paid-reasoner",
              "name": "Paid Reasoner",
              "context_length": 32768,
              "pricing": { "prompt": "0.000001", "completion": "0.000002" },
              "supported_parameters": ["tools", "reasoning"]
            }
          ]
        }
        """;

    private const string GeminiJson = """
        {
          "models": [
            {
              "name": "models/gemini-4-hydrogen",
              "displayName": "Gemini 4 Hydrogen",
              "inputTokenLimit": 1048576,
              "supportedGenerationMethods": ["generateContent"]
            },
            {
              "name": "models/gemini-3.8-flash",
              "displayName": "Gemini 3.8 Flash",
              "inputTokenLimit": 1048576,
              "supportedGenerationMethods": ["generateContent"]
            }
          ]
        }
        """;

    private const string OllamaJson = """
        {
          "models": [
            {
              "name": "qwen3:8b",
              "model": "qwen3:8b",
              "capabilities": ["tools", "thinking"]
            }
          ]
        }
        """;

    private const string OpenCodeJson = """
        [
          {
            "model": "openrouter/free",
            "supportsTools": true,
            "supportsReasoning": false
          }
        ]
        """;

    public ModelCatalogDiscoveryTests()
    {
        Environment.SetEnvironmentVariable(OpenRouterKeyVariable, "test-key");
        Environment.SetEnvironmentVariable(GeminiKeyVariable, "test-key");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(OpenRouterKeyVariable, null);
        Environment.SetEnvironmentVariable(GeminiKeyVariable, null);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_DiscoverModels_aggregates_models_from_all_providers()
    {
        var service = CreateAllProvidersService(CreateDefaultHandler());

        var models = await service.DiscoverModelsAsync();

        Assert.NotEmpty(models);
        Assert.Contains(models, m => m.Provider == "openrouter");
        Assert.Contains(models, m => m.Provider == "gemini");
        Assert.Contains(models, m => m.Provider == "ollama");
        Assert.Contains(models, m => m.Provider == "opencode");
        Assert.Equal(models.Count, models.Select(m => $"{m.Provider}:{m.Model}").Distinct().Count());
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_GetProviderModels_works_for_specific_providers()
    {
        var service = CreateAllProvidersService(CreateDefaultHandler());

        string[] providers = ["openrouter", "gemini", "ollama", "opencode"];
        foreach (var provider in providers)
        {
            var models = await service.GetProviderModelsAsync(provider);
            Assert.NotEmpty(models);
            Assert.All(models, m => Assert.Equal(provider, m.Provider));
            Assert.True(service.IsProviderEnabled(provider));
        }
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Cache_ttl_behavior_10min()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            "{\"data\":[{\"id\":\"vendor/model-" + Interlocked.Increment(ref calls) + "\",\"pricing\":{\"prompt\":\"0\",\"completion\":\"0\"}}]}"));
        var time = new TestTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var service = CreateOpenRouterService(handler, time, cacheDurationMinutes: 10);

        var models1 = await service.GetProviderModelsAsync("openrouter");
        var models2 = await service.GetProviderModelsAsync("openrouter");

        Assert.Equal("vendor/model-1", Assert.Single(models1).Model);
        Assert.Equal("vendor/model-1", Assert.Single(models2).Model);
        Assert.Equal(1, calls);
        var fresh = service.GetCacheStatus("openrouter");
        Assert.True(fresh.HasCache);
        Assert.False(fresh.Stale);
        Assert.NotNull(fresh.FetchedAt);

        time.Advance(TimeSpan.FromMinutes(11));
        var stale = service.GetCacheStatus("openrouter");
        Assert.True(stale.HasCache);
        Assert.True(stale.Stale);

        var models3 = await service.GetProviderModelsAsync("openrouter");
        Assert.Equal("vendor/model-2", Assert.Single(models3).Model);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Refresh_bypasses_cache()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            "{\"data\":[{\"id\":\"vendor/model-" + Interlocked.Increment(ref calls) + "\",\"pricing\":{\"prompt\":\"0\",\"completion\":\"0\"}}]}"));
        var service = CreateOpenRouterService(handler);

        var first = await service.GetProviderModelsAsync("openrouter");
        var cached = await service.GetProviderModelsAsync("openrouter");
        Assert.Equal("vendor/model-1", Assert.Single(first).Model);
        Assert.Equal("vendor/model-1", Assert.Single(cached).Model);
        Assert.Equal(1, calls);

        var refreshed = await service.GetProviderModelsAsync("openrouter", refresh: true);
        Assert.Equal("vendor/model-2", Assert.Single(refreshed).Model);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Canceled_fetch_is_not_cached()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = CreateOpenRouterService(new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json("{}")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetProviderModelsAsync("openrouter", cts.Token));

        var status = service.GetCacheStatus("openrouter");
        Assert.False(status.HasCache);
        Assert.False(status.Stale);
        Assert.Null(status.FetchedAt);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Filter_freeOnly_respects_filtering()
    {
        var models = SampleModels();

        var filtered = ModelsEndpoints.ApplyFilters(models, freeOnly: true, toolsOnly: null, noReasoning: null);

        Assert.NotEmpty(filtered);
        Assert.All(filtered, m => Assert.True(m.IsFree));
        Assert.DoesNotContain(filtered, m => m.Model == "paid-reasoner");
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Filter_toolsOnly_respects_filtering()
    {
        var models = SampleModels();

        var filtered = ModelsEndpoints.ApplyFilters(models, freeOnly: null, toolsOnly: true, noReasoning: null);

        Assert.NotEmpty(filtered);
        Assert.All(filtered, m => Assert.True(m.SupportsTools));
        Assert.Contains(filtered, m => m.Model == "free-tools");
        Assert.DoesNotContain(filtered, m => m.Model == "free-noreason");
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Filter_noReasoning_respects_filtering()
    {
        var models = SampleModels();

        var noReasoning = ModelsEndpoints.ApplyFilters(models, freeOnly: null, toolsOnly: null, noReasoning: true);
        var withReasoning = ModelsEndpoints.ApplyFilters(models, freeOnly: null, toolsOnly: null, noReasoning: false);

        Assert.NotEmpty(noReasoning);
        Assert.All(noReasoning, m => Assert.False(m.SupportsReasoning));
        Assert.Contains(noReasoning, m => m.Model == "free-noreason");
        Assert.DoesNotContain(noReasoning, m => m.Model == "paid-reasoner");

        Assert.Equal("paid-reasoner", Assert.Single(withReasoning).Model);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Handles_invalid_provider_gracefully()
    {
        var service = CreateOpenRouterService(CreateDefaultHandler());

        var invalidModels = await service.GetProviderModelsAsync("invalid-provider");

        Assert.NotNull(invalidModels);
        Assert.Empty(invalidModels);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Handles_null_provider_as_all()
    {
        var service = CreateAllProvidersService(CreateDefaultHandler());

        var allModels = await service.GetProviderModelsAsync(null!);

        Assert.NotNull(allModels);
        Assert.NotEmpty(allModels);
        Assert.Contains(allModels, m => m.Provider == "openrouter");
        Assert.Contains(allModels, m => m.Provider == "opencode");
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Fallback_handles_http_failure()
    {
        var service = CreateOpenRouterService(new StubHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var models = await service.GetProviderModelsAsync("openrouter");

        Assert.NotNull(models);
        Assert.Empty(models);
        Assert.False(service.GetCacheStatus("openrouter").HasCache);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Fallback_handles_cli_failure()
    {
        var service = CreateOpenCodeService(
            _ => throw new InvalidOperationException("opencode failed in test"));

        var models = await service.GetProviderModelsAsync("opencode");

        Assert.NotNull(models);
        Assert.Empty(models);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Parses_OpenRouter_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        var service = CreateOpenRouterService(new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(OpenRouterJson)));

        var models = await service.GetProviderModelsAsync("openrouter");

        Assert.Equal(2, models.Count);

        var free = Assert.Single(models.Where(m => m.Model == "openrouter/free-tools"));
        Assert.True(free.IsFree);
        Assert.True(free.SupportsTools);
        Assert.False(free.SupportsReasoning);
        Assert.Equal(8192, free.ContextTokens);
        Assert.Equal(0m, free.InputPerMillion);

        var paid = Assert.Single(models.Where(m => m.Model == "vendor/paid-reasoner"));
        Assert.False(paid.IsFree);
        Assert.True(paid.SupportsTools);
        Assert.True(paid.SupportsReasoning);
        Assert.Equal(32768, paid.ContextTokens);
        Assert.Equal(1m, paid.InputPerMillion);
        Assert.Equal(2m, paid.OutputPerMillion);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Parses_Gemini_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        var service = CreateGeminiService(new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(GeminiJson)));

        var models = await service.GetProviderModelsAsync("gemini");

        Assert.Equal(2, models.Count);
        var model = Assert.Single(models.Where(m => m.Model == "gemini-4-hydrogen"));
        Assert.Equal("Gemini 4 Hydrogen", model.Name);
        Assert.Equal(1048576, model.ContextTokens);
        Assert.True(model.IsFree);
        Assert.True(model.SupportsTools);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Parses_Ollama_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        var service = CreateOllamaService(new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(OllamaJson)));

        var models = await service.GetProviderModelsAsync("ollama");

        var model = Assert.Single(models);
        Assert.Equal("qwen3:8b", model.Model);
        Assert.True(model.IsFree);
        Assert.True(model.SupportsTools);
        Assert.True(model.SupportsReasoning);
    }

    [Fact]
    public async Task ModelCatalogDiscoveryService_Parses_OpenCode_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        var service = CreateOpenCodeService(_ => Task.FromResult(OpenCodeJson));

        var models = await service.GetProviderModelsAsync("opencode");

        var model = Assert.Single(models);
        Assert.Equal("openrouter/free", model.Model);
        Assert.True(model.IsFree);
        Assert.True(model.SupportsTools);
        Assert.False(model.SupportsReasoning);
    }

    private static DiscoveredModel[] SampleModels() =>
    [
        new DiscoveredModel { Provider = "test", Model = "free-tools", IsFree = true, SupportsTools = true, SupportsReasoning = false },
        new DiscoveredModel { Provider = "test", Model = "free-noreason", IsFree = true, SupportsTools = false, SupportsReasoning = false },
        new DiscoveredModel { Provider = "test", Model = "paid-reasoner", IsFree = false, SupportsTools = true, SupportsReasoning = true },
    ];

    private static StubHttpMessageHandler CreateDefaultHandler() => new(request =>
        request.RequestUri!.Host switch
        {
            "openrouter.test" => StubHttpMessageHandler.Json(OpenRouterJson),
            "gemini.test" => StubHttpMessageHandler.Json(GeminiJson),
            "ollama.test" => StubHttpMessageHandler.Json(OllamaJson),
            _ => StubHttpMessageHandler.Json("{}"),
        });

    private static ModelCatalogDiscoveryService CreateAllProvidersService(StubHttpMessageHandler handler) =>
        new(
            time: TimeProvider.System,
            openRouterOptions: Options.Create(new OpenRouterOptions
            {
                Enabled = true,
                BaseUrl = "https://openrouter.test/api/v1",
                ApiKeyVariable = OpenRouterKeyVariable,
                Models = ["nvidia/nemotron-3-ultra-550b-a55b:free", "openrouter/free"],
            }),
            geminiOptions: Options.Create(new GeminiOptions
            {
                Enabled = true,
                BaseUrl = "https://gemini.test/v1beta",
                ApiKeyVariable = GeminiKeyVariable,
                Model = "gemini-4-hydrogen",
            }),
            ollamaOptions: Options.Create(new OllamaOptions { Enabled = true, BaseUrl = "https://ollama.test" }),
            openCodeOptions: Options.Create(new OpenCodeOptions { Enabled = true, Executable = "unused-opencode" }),
            httpClient: new HttpClient(handler),
            openCodeCliOutput: _ => Task.FromResult(OpenCodeJson));

    private static ModelCatalogDiscoveryService CreateOpenRouterService(
        StubHttpMessageHandler handler, TimeProvider? time = null, int cacheDurationMinutes = 30) =>
        new(
            geminiOptions: null, ollamaOptions: null, openCodeOptions: null,
            openRouterOptions: Options.Create(new OpenRouterOptions
            {
                Enabled = true,
                BaseUrl = "https://openrouter.test/api/v1",
                ApiKeyVariable = OpenRouterKeyVariable,
                Models = ["nvidia/nemotron-3-ultra-550b-a55b:free", "openrouter/free"],
            }),
            cacheDurationMinutes: cacheDurationMinutes,
            httpClient: new HttpClient(handler),
            time: time ?? TimeProvider.System);

    private static ModelCatalogDiscoveryService CreateGeminiService(StubHttpMessageHandler handler) =>
        new(
            openRouterOptions: null, ollamaOptions: null, openCodeOptions: null, time: TimeProvider.System,
            geminiOptions: Options.Create(new GeminiOptions
            {
                Enabled = true,
                BaseUrl = "https://gemini.test/v1beta",
                ApiKeyVariable = GeminiKeyVariable,
                Model = "gemini-4-hydrogen",
            }),
            httpClient: new HttpClient(handler));

    private static ModelCatalogDiscoveryService CreateOllamaService(StubHttpMessageHandler handler) =>
        new(
            openRouterOptions: null, geminiOptions: null, openCodeOptions: null, time: TimeProvider.System,
            ollamaOptions: Options.Create(new OllamaOptions { Enabled = true, BaseUrl = "https://ollama.test" }),
            httpClient: new HttpClient(handler));

    private static ModelCatalogDiscoveryService CreateOpenCodeService(
        Func<CancellationToken, Task<string>> openCodeCliOutput) =>
        new(
            openRouterOptions: null, geminiOptions: null, ollamaOptions: null, time: TimeProvider.System,
            openCodeOptions: Options.Create(new OpenCodeOptions { Enabled = true, Executable = "unused-opencode" }),
            openCodeCliOutput: openCodeCliOutput);

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        public List<Uri> Requests { get; } = [];

        public static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            Requests.Add(request.RequestUri!);
            return Task.FromResult(responder(request));
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan interval) => _now += interval;
    }
}
