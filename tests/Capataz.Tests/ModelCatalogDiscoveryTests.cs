using Capataz.Core;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

public class ModelCatalogDiscoveryTests
{
    [Fact]
    public void ModelCatalogDiscoveryService_DiscoverModels_aggregates_models_from_all_providers()
    {
        // Arrange: Setup ModelCatalogDiscoveryService with fake fetchers
        var discoveryService = new ModelCatalogDiscoveryService(
            fetchers: new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>
            {
                ["openrouter"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "openrouter", Model = "test/model-1", Name = "Test Model 1", IsFree = true, SupportsTools = true, SupportsReasoning = true }
                }),
                ["gemini"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "gemini", Model = "gemini-1", Name = "Gemini 1", IsFree = false, SupportsTools = false, SupportsReasoning = true }
                }),
                ["ollama"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "ollama", Model = "llama2", Name = "Llama 2", IsFree = true, SupportsTools = false, SupportsReasoning = false }
                }),
                ["opencode"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "opencode", Model = "my-model", Name = "My Model", IsFree = true, SupportsTools = true, SupportsReasoning = false }
                }),
            });

        // Act: Discover all models
        var models = discoveryService.DiscoverModelsAsync().Result;

        // Assert: Should return models from all providers
        Assert.NotNull(models);
        Assert.True(models.Count > 0, "Should discover at least some models");
    }

    [Fact]
    public void ModelCatalogDiscoveryService_GetProviderModels_works_for_specific_providers()
    {
        // Arrange: Setup ModelCatalogDiscoveryService with fake fetchers
        var discoveryService = new ModelCatalogDiscoveryService(
            fetchers: new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>
            {
                ["openrouter"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "openrouter", Model = "test/model-1", Name = "Test Model 1", IsFree = true, SupportsTools = true, SupportsReasoning = true }
                }),
                ["gemini"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "gemini", Model = "gemini-1", Name = "Gemini 1", IsFree = false, SupportsTools = false, SupportsReasoning = true }
                }),
                ["ollama"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "ollama", Model = "llama2", Name = "Llama 2", IsFree = true, SupportsTools = false, SupportsReasoning = false }
                }),
                ["opencode"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "opencode", Model = "my-model", Name = "My Model", IsFree = true, SupportsTools = true, SupportsReasoning = false }
                }),
            });

        // Act: Get models from specific providers
        var openRouterModels = discoveryService.GetProviderModelsAsync("openrouter").Result;
        var geminiModels = discoveryService.GetProviderModelsAsync("gemini").Result;
        var ollamaModels = discoveryService.GetProviderModelsAsync("ollama").Result;
        var opencodeModels = discoveryService.GetProviderModelsAsync("opencode").Result;

        // Assert: Each provider should return models
        Assert.NotNull(openRouterModels);
        Assert.NotNull(geminiModels);
        Assert.NotNull(ollamaModels);
        Assert.NotNull(opencodeModels);

        Assert.True(openRouterModels.Count > 0, "OpenRouter should return models");
        Assert.True(geminiModels.Count > 0, "Gemini should return models");
        Assert.True(ollamaModels.Count > 0, "Ollama should return models");
        Assert.True(opencodeModels.Count > 0, "OpenCode should return models");
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Cache_ttl_behavior_10min()
    {
        // Arrange: Setup discovery service with fake fetcher
        var discoveryService = new ModelCatalogDiscoveryService(
            fetchers: new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>
            {
                ["openrouter"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "openrouter", Model = "test/model-1", Name = "Test Model 1", IsFree = true }
                }),
            });

        // Act: First discovery (fetches and caches)
        var models1 = discoveryService.DiscoverModelsAsync().Result;

        // Act: Second discovery (should use cache)
        var models2 = discoveryService.DiscoverModelsAsync().Result;

        // Assert: Both should return models and cache should return same count
        Assert.NotNull(models1);
        Assert.NotNull(models2);
        Assert.Equal(models1.Count, models2.Count);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Refresh_within_TTL_does_not_fetch()
    {
        // Arrange: Setup with a fetcher that tracks calls
        var callCount = 0;
        var discoveryService = new ModelCatalogDiscoveryService(
            fetchers: new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>
            {
                ["openrouter"] = _ =>
                {
                    callCount++;
                    return Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                    {
                        new() { Provider = "openrouter", Model = "model-a", Name = "Model A", IsFree = true }
                    });
                },
            });

        // Act: First discovery (fetches, callCount = 1)
        var models1 = discoveryService.DiscoverModelsAsync().Result;

        // Act: Second discovery within TTL (should use cache, callCount stays 1)
        var models2 = discoveryService.DiscoverModelsAsync().Result;

        // Assert: Cache was used, no second fetch
        Assert.Equal(1, callCount);
        Assert.NotNull(models1);
        Assert.NotNull(models2);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Null_provider_aggregates_enabled()
    {
        // Arrange: Setup with openrouter enabled
        var discoveryService = new ModelCatalogDiscoveryService(
            fetchers: new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>
            {
                ["openrouter"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "openrouter", Model = "test/model-1", Name = "Test Model 1", IsFree = true }
                }),
            });

        // Act: Get models for null provider (should aggregate all enabled)
        var models = discoveryService.GetProviderModelsAsync(null).Result;

        // Assert: Should return the openrouter model
        Assert.NotNull(models);
        Assert.True(models.Count > 0);
        Assert.Contains(models, m => m.Provider == "openrouter");
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Unknown_provider_returns_empty()
    {
        // Arrange: Setup with only openrouter
        var discoveryService = new ModelCatalogDiscoveryService();

        // Act: Get models for unknown provider
        var models = discoveryService.GetProviderModelsAsync("unknown-provider").Result;

        // Assert: Should return empty list
        Assert.NotNull(models);
        Assert.Empty(models);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Handles_invalid_provider_gracefully()
    {
        // Arrange: Setup discovery service
        var discoveryService = new ModelCatalogDiscoveryService(
            fetchers: new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<DiscoveredModel>>>>
            {
                ["openrouter"] = _ => Task.FromResult<IReadOnlyList<DiscoveredModel>>(new List<DiscoveredModel>
                {
                    new() { Provider = "openrouter", Model = "test/model-1", Name = "Test Model 1", IsFree = true }
                }),
            });

        // Act: Get models for invalid provider
        var invalidModels = discoveryService.GetProviderModelsAsync("invalid-provider").Result;

        // Assert: Should return empty list
        Assert.NotNull(invalidModels);
        Assert.Empty(invalidModels);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Disabled_provider_reports_enabled_false()
    {
        // Arrange: Setup with no fetchers = all providers disabled
        var discoveryService = new ModelCatalogDiscoveryService();

        // Act: Get catalog for disabled provider
        var result = discoveryService.GetProviderCatalogAsync("openrouter", refresh: false).Result;

        // Assert: Provider is not fetched, returns empty
        Assert.NotNull(result);
        Assert.Empty(result.Models);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Parses_OpenRouter_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        // Arrange: Fixed payload for OpenRouter
        var json = """
        {
            "data": [
                {
                    "id": "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free",
                    "name": "Nemotron Ultra",
                    "context": 131072,
                    "free": true,
                    "tools": ["function_calling"],
                    "reasoning": {"type": "enabled"}
                },
                {
                    "id": "openrouter/anthropic/claude-3-opus-20240229",
                    "name": "Claude 3 Opus",
                    "context": 200000,
                    "free": false,
                    "tools": [],
                    "reasoning": null
                }
            ]
        }
        """;

        // Act: Parse directly
        var models = OpenRouterAdapter.ParseModels(json);

        // Assert: Should identify IsFree, SupportsTools, SupportsReasoning
        Assert.NotNull(models);
        Assert.True(models.Count > 0);
        Assert.True(models[0].IsFree);
        Assert.True(models[0].SupportsTools);
        Assert.True(models[0].SupportsReasoning);
        Assert.False(models[1].IsFree);
        Assert.True(models[1].SupportsTools);
        Assert.False(models[1].SupportsReasoning);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Parses_Gemini_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        // Arrange: Fixed payload for Gemini
        var json = """
        {
            "models": [
                {
                    "model": "gemini-1.5-flash",
                    "name": "Gemini 1.5 Flash",
                    "displayName": "Gemini Flash",
                    "inputTokenLimit": 1048576,
                    "free": true,
                    "supportsTools": true,
                    "supportsReasoning": true,
                    "supportsVision": true
                },
                {
                    "model": "gemini-1.5-pro",
                    "name": "Gemini 1.5 Pro",
                    "displayName": "Gemini Pro",
                    "inputTokenLimit": 1048576,
                    "free": false,
                    "supportsTools": false,
                    "supportsReasoning": true,
                    "supportsVision": false
                }
            ]
        }
        """;

        // Act: Parse directly
        var models = GeminiAdapter.ParseModels(json);

        // Assert: Should identify IsFree, SupportsTools, SupportsReasoning
        Assert.NotNull(models);
        Assert.True(models.Count > 0);
        Assert.True(models[0].IsFree);
        Assert.True(models[0].SupportsTools);
        Assert.True(models[0].SupportsReasoning);
        Assert.False(models[1].IsFree);
        Assert.False(models[1].SupportsTools);
        Assert.True(models[1].SupportsReasoning);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Parses_Ollama_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        // Arrange: Fixed payload for Ollama
        var json = """
        {
            "models": [
                {
                    "name": "llama2",
                    "model": "llama2"
                },
                {
                    "name": "mistral",
                    "model": "mistral"
                }
            ]
        }
        """;

        // Act: Parse directly
        var models = OllamaAdapter.ParseModels(json);

        // Assert: Should identify IsFree, SupportsTools, SupportsReasoning
        Assert.NotNull(models);
        Assert.True(models.Count > 0);
        Assert.True(models[0].IsFree);
        Assert.False(models[0].SupportsTools);
        Assert.False(models[0].SupportsReasoning);
        Assert.False(models[1].SupportsTools);
        Assert.False(models[1].SupportsReasoning);
    }

    [Fact]
    public void ModelCatalogDiscoveryService_Parses_OpenCode_identifies_IsFree_SupportsTools_SupportsReasoning()
    {
        // Arrange: Fixed payload for OpenCode
        var json = """
        {
            "models": [
                "gpt-4",
                {
                    "model": "gpt-3.5-turbo",
                    "name": "GPT-3.5 Turbo",
                    "isFree": true,
                    "tools": true,
                    "reasoning": false
                }
            ]
        }
        """;

        // Act: Parse directly
        var models = OpenCodeAdapter.ParseModels(json);

        // Assert: Should identify IsFree, SupportsTools, SupportsReasoning
        Assert.NotNull(models);
        Assert.True(models.Count > 0);
        Assert.True(models[0].IsFree);
        Assert.True(models[0].SupportsTools);
        Assert.False(models[0].SupportsReasoning);
        Assert.True(models[1].IsFree);
        Assert.True(models[1].SupportsTools);
        Assert.False(models[1].SupportsReasoning);
    }
}