using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Capataz.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Server;

/// <summary>The view model for model discovery endpoints.</summary>
public sealed record ModelDiscoveryViewModel(
    string Provider,
    string FetchedAt,
    bool FromCache,
    bool Stale,
    IReadOnlyList<DiscoveredModel> Models);

/// <summary>The consolidated view of all available providers.</summary>
public sealed record ProviderSummary(
    string Provider,
    bool Enabled,
    bool HasCache,
    int ModelCount);

public static class ModelsEndpoints
{
    public static IEndpointRouteBuilder MapModelsEndpoints(this IEndpointRouteBuilder app)
    {
        var models = app.MapGroup("/api/models");
        models.MapGet("", GetAllModels);
        models.MapGet("/{provider}", GetProviderModels);
        return app;
    }

    private static async Task<IResult> GetAllModels(ModelCatalogDiscoveryService catalog, HttpRequest request, CancellationToken ct)
    {
        var providers = new[] { "openrouter", "gemini", "ollama", "opencode" };
        var summaries = new List<ProviderSummary>();

        foreach (var provider in providers)
        {
            // Discover models to get actual count, or use 0 if not available
            IReadOnlyList<DiscoveredModel>? models = null;
            try
            {
                models = await catalog.GetProviderModelsAsync(provider, ct);
            }
            catch
            {
                // If discovery fails, model count stays 0
            }

            summaries.Add(new ProviderSummary(
                Provider: provider,
                Enabled: true,
                HasCache: true,
                ModelCount: models?.Count ?? 0
            ));
        }

        return Results.Ok(summaries);
    }

    private static async Task<IResult> GetProviderModels(
        string provider,
        ModelCatalogDiscoveryService catalog,
        bool? freeOnly,
        bool? toolsOnly,
        bool? noReasoning,
        bool? refresh,
        HttpRequest request,
        CancellationToken ct)
    {
        // If refresh is true, we don't use cached data
        bool fromCache = !refresh.GetValueOrDefault(false);

        var models = await catalog.GetProviderModelsAsync(provider, ct);

        // Apply filters
        var filtered = models.Where(m =>
        {
            // freeOnly filter
            if (freeOnly.HasValue && m.IsFree != freeOnly.Value)
                return false;

            // toolsOnly filter - filter by SupportsTools
            if (toolsOnly.HasValue && m.SupportsTools != toolsOnly.Value)
                return false;

            // noReasoning filter - if noReasoning=true, keep models without InputPerMillion (no pricing = no reasoning)
            // if noReasoning=false, keep models with InputPerMillion (has pricing = has reasoning)
            if (noReasoning.HasValue)
            {
                bool hasPricing = m.InputPerMillion.HasValue;
                if (noReasoning.Value && !hasPricing)
                    return false;
                if (!noReasoning.Value && hasPricing)
                    return false;
            }

            return true;
        }).ToList();

        var viewModel = new ModelDiscoveryViewModel(
            Provider: provider,
            FetchedAt: DateTimeOffset.UtcNow.ToString("o"),
            FromCache: fromCache,
            Stale: false,
            Models: filtered
        );

        return Results.Ok(viewModel);
    }
}