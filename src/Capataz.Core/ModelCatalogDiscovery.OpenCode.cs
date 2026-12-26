using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Capataz.Core.Processes;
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
    private readonly Func<CancellationToken, Task<string>> _runCli;

    /// <summary>How long the CLI may take to list its models before it is stopped.</summary>
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(30);

    /// <param name="options">OpenCode settings.</param>
    /// <param name="cache">Cache of discovered models; null = one of its own.</param>
    /// <param name="time">Clock; null = the system clock.</param>
    /// <param name="runCli">Returns the JSON the CLI prints; null = run the configured executable.</param>
    public OpenCodeAdapter(
        IOptions<OpenCodeOptions> options,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null,
        Func<CancellationToken, Task<string>>? runCli = null)
    {
        _runCli = runCli ?? RunCliAsync;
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
            var models = ParseModels(await _runCli(ct).ConfigureAwait(false));
            _cache.Set("opencode", models);
            return models;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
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

    /// <summary>
    /// Runs the CLI and returns its standard output, or an empty string when it times out or exits with an error.
    /// ProcessRunner drains both output streams and stops the process tree on timeout or cancellation.
    /// </summary>
    private async Task<string> RunCliAsync(CancellationToken ct)
    {
        var output = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = _options.Value.Executable,
                Arguments = ["list", "--format", "json"],
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                // Closed right away, so the CLI cannot wait for input from the console of this process.
                StandardInput = "",
            },
            line =>
            {
                if (line.Stream == OutputStream.StdOut)
                {
                    lock (output)
                        output.AppendLine(line.Text);
                }
                return ValueTask.CompletedTask;
            },
            CliTimeout,
            ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0)
            return "";

        lock (output)
            return output.ToString();
    }

    private static List<DiscoveredModel> ParseModels(string output)
    {
        var models = new List<DiscoveredModel>();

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