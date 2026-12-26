using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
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
    private readonly Func<CancellationToken, Task<string>>? _runCli;

    public OpenCodeAdapter(
        IOptions<OpenCodeOptions> options,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null,
        Func<CancellationToken, Task<string>>? runCli = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cache = cache ?? new ModelCatalogCache(time: time);
        _runCli = runCli;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default) =>
        GetProviderModelsAsync(provider, refresh: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(
        string? provider, bool refresh, CancellationToken ct = default)
    {
        if (!string.Equals(provider, "opencode", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.GetEntry("opencode");
        if (!refresh && cached is { Stale: false })
            return cached.Models;

        try
        {
            var models = ParseModels(await ListModelsViaCliAsync(ct).ConfigureAwait(false));
            _cache.Set("opencode", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return cached?.Models ?? Array.Empty<DiscoveredModel>();
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(CancellationToken ct = default) =>
        DiscoverModelsAsync(refresh: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(
        bool refresh, CancellationToken ct = default)
    {
        return await GetProviderModelsAsync("opencode", refresh, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public bool IsProviderEnabled(string provider) =>
        string.Equals(provider, "opencode", StringComparison.OrdinalIgnoreCase) && _options.Value.Enabled;

    /// <inheritdoc />
    public ModelCatalogCacheStatus GetCacheStatus(string provider) =>
        IsProviderEnabled(provider)
            ? _cache.GetStatus("opencode")
            : new ModelCatalogCacheStatus(false, false, null);

    private Task<string> ListModelsViaCliAsync(CancellationToken ct) =>
        _runCli is not null ? _runCli(ct) : RunCliAsync(ct);

    private async Task<string> RunCliAsync(CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.Value.Executable,
            Arguments = "list --format json",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.CurrentDirectory
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("OpenCode CLI did not start.");

        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process may have exited before stdin was closed.
        }

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);

            return process.ExitCode == 0 ? await stdoutTask.ConfigureAwait(false) : "";
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
            throw;
        }
    }

    private static List<DiscoveredModel> ParseModels(string output)
    {
        var models = new List<DiscoveredModel>();
        if (string.IsNullOrWhiteSpace(output))
            return models;

        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                    AddModel(el, models);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("models", out var modelsArray)
                && modelsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in modelsArray.EnumerateArray())
                    AddModel(el, models);
            }
        }
        catch (JsonException)
        {
            // Malformed JSON; return what we have
        }

        return models;
    }

    private static void AddModel(JsonElement el, List<DiscoveredModel> models)
    {
        string? modelName;
        var supportsTools = false;
        var supportsReasoning = false;
        var isFree = true;

        if (el.ValueKind == JsonValueKind.String)
        {
            modelName = el.GetString();
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            modelName = ReadString(el, "model") ?? ReadString(el, "id") ?? ReadString(el, "name");

            var parameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var propertyName in new[] { "supported_parameters", "capabilities" })
            {
                if (el.TryGetProperty(propertyName, out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value)
                            parameters.Add(value);
                    }
                }
            }

            supportsTools = parameters.Contains("tools") || parameters.Contains("tool")
                || ReadBool(el, "tools") == true
                || ReadBool(el, "supportsTools") == true;
            supportsReasoning = parameters.Contains("reasoning") || parameters.Contains("thinking")
                || ReadBool(el, "reasoning") == true
                || ReadBool(el, "supportsReasoning") == true;
            isFree = ReadBool(el, "free") ?? true;
        }
        else
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(modelName))
            return;

        models.Add(new DiscoveredModel
        {
            Provider = "opencode",
            Model = modelName,
            Name = modelName,
            IsFree = isFree,
            SupportsTools = supportsTools,
            SupportsReasoning = supportsReasoning,
            InputPerMillion = isFree ? 0m : null,
            OutputPerMillion = isFree ? 0m : null,
        });
    }

    private static string? ReadString(JsonElement el, string property) =>
        el.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? ReadBool(JsonElement el, string property) =>
        el.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
}
