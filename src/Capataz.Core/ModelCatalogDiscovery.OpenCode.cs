using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Capataz.Core;

/// <summary>
/// Adapter that discovers models from the OpenCode CLI.
/// The OpenCode CLI can list models with `opencode list --format json`.
/// </summary>
public sealed class OpenCodeAdapter : IModelCatalogDiscovery
{
    private readonly IOptions<OpenCodeOptions> _options;
    private readonly ModelCatalogCache _cache;
    private readonly TimeProvider _time;

    public OpenCodeAdapter(
        IOptions<OpenCodeOptions> options,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cache = cache ?? new ModelCatalogCache();
        _time = time ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "opencode")
            return System.Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return System.Array.Empty<DiscoveredModel>();

        // Check cache first
        var cached = _cache.Get("opencode");
        if (cached is not null)
            return cached;

        try
        {
            // Use OpenCode CLI to list models
            var models = await ListModelsViaCliAsync(ct).ConfigureAwait(false);
            _cache.Set("opencode", models);
            return models;
        }
        catch (Exception)
        {
            _cache.Set("opencode", System.Array.Empty<DiscoveredModel>());
            return System.Array.Empty<DiscoveredModel>();
        }
    }

    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        var all = new System.Collections.Generic.List<DiscoveredModel>();

        var opencodeModels = await GetProviderModelsAsync("opencode", ct).ConfigureAwait(false);
        all.AddRange(opencodeModels);

        return all;
    }

    private async Task<List<DiscoveredModel>> ListModelsViaCliAsync(CancellationToken ct)
    {
        var models = new List<DiscoveredModel>();

        // Use OpenCode CLI to list models in JSON format
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.Value.Executable,
            Arguments = "list --format json",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };

        using var process = Process.Start(startInfo);
        if (process is null)
            return models;

        string output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        string error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            // If CLI fails, return empty
            return models;
        }

        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return models;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var modelName = el.TryGetProperty("model", out var m) ? m.GetString() : null;
                if (string.IsNullOrWhiteSpace(modelName))
                    continue;

                models.Add(new DiscoveredModel
                {
                    Provider = "opencode",
                    Model = modelName,
                    Name = modelName,
                    IsFree = true,  // OpenCode models are free
                    SupportsTools = false,
                    SupportsReasoning = false,
                    InputPerMillion = 0m,
                    OutputPerMillion = 0m,
                });
            }
        }
        catch (Exception)
        {
            // Malformed JSON; return what we have
        }

        return models;
    }
}