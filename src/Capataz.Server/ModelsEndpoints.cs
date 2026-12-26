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
    private static readonly string[] Providers = ["openrouter", "gemini", "ollama", "opencode"];

    public static IEndpointRouteBuilder MapModelsEndpoints(this IEndpointRouteBuilder app)
    {
        var models = app.MapGroup("/api/models");
        models.MapGet("", GetAllModels);
        models.MapGet("/{provider}", GetProviderModels);
        return app;
    }

    private static async Task<IResult> GetAllModels(
        IModelCatalogDiscovery catalog,
        bool? refresh,
        HttpRequest request,
        CancellationToken ct)
    {
        var summaries = new List<ProviderSummary>();
        var shouldRefresh = refresh.GetValueOrDefault(false);

        foreach (var provider in Providers)
        {
            var enabled = catalog.IsProviderEnabled(provider);
            IReadOnlyList<DiscoveredModel>? models = null;

            if (enabled)
            {
                try
                {
                    models = await catalog.GetProviderModelsAsync(provider, shouldRefresh, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // If discovery fails, model count stays 0.
                }
            }

            var status = catalog.GetCacheStatus(provider);
            summaries.Add(new ProviderSummary(
                Provider: provider,
                Enabled: enabled,
                HasCache: status.HasCache,
                ModelCount: models?.Count ?? 0));
        }

        return Results.Ok(summaries);
    }

    private static async Task<IResult> GetProviderModels(
        string provider,
        IModelCatalogDiscovery catalog,
        bool? freeOnly,
        bool? toolsOnly,
        bool? noReasoning,
        bool? refresh,
        HttpRequest request,
        CancellationToken ct)
    {
        var shouldRefresh = refresh.GetValueOrDefault(false);
        var before = catalog.GetCacheStatus(provider);

        var models = await catalog.GetProviderModelsAsync(provider, shouldRefresh, ct);
        var filtered = ApplyFilters(models, freeOnly, toolsOnly, noReasoning);
        var status = catalog.GetCacheStatus(provider);

        var viewModel = new ModelDiscoveryViewModel(
            Provider: provider,
            FetchedAt: (status.FetchedAt ?? DateTimeOffset.UtcNow).ToString("o"),
            FromCache: !shouldRefresh && before.HasCache && !before.Stale,
            Stale: status.Stale,
            Models: filtered);

        return Results.Ok(viewModel);
    }

    /// <summary>Applies the catalog's quick filters to a model list.</summary>
    public static IReadOnlyList<DiscoveredModel> ApplyFilters(
        IEnumerable<DiscoveredModel> models,
        bool? freeOnly,
        bool? toolsOnly,
        bool? noReasoning)
    {
        return models.Where(m =>
        {
            if (freeOnly.HasValue && m.IsFree != freeOnly.Value)
                return false;

            if (toolsOnly.HasValue && m.SupportsTools != toolsOnly.Value)
                return false;

            // noReasoning=true keeps models without reasoning; false keeps models with reasoning.
            if (noReasoning.HasValue && m.SupportsReasoning == noReasoning.Value)
                return false;

            return true;
        }).ToList();
    }
}
