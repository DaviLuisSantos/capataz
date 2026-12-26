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
/// The OpenCode CLI lists models with `opencode list --format json`.
/// </summary>
public sealed class OpenCodeAdapter : IModelCatalogAdapter
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly IOptions<OpenCodeOptions> _options;
    private readonly ModelCatalogCache _cache;

    public string Provider => "opencode";

    public OpenCodeAdapter(
        IOptions<OpenCodeOptions> options,
        ModelCatalogCache? cache = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cache = cache ?? new ModelCatalogCache(time: time);
    }

    public async Task<IReadOnlyList<DiscoveredModel>> GetProviderModelsAsync(string provider, CancellationToken ct = default)
    {
        if (provider != "opencode")
            return Array.Empty<DiscoveredModel>();

        if (!_options.Value.Enabled)
            return Array.Empty<DiscoveredModel>();

        var cached = _cache.Get("opencode");
        if (cached is not null)
            return cached;

        try
        {
            var models = await FetchModelsAsync(ct).ConfigureAwait(false);
            _cache.Set("opencode", models);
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
        await GetProviderModelsAsync("opencode", ct).ConfigureAwait(false);

    Task<IReadOnlyList<DiscoveredModel>> IModelCatalogAdapter.FetchModelsAsync(CancellationToken ct) => FetchModelsAsync(ct);

    /// <summary>Runs the OpenCode CLI and parses its JSON list; throws on failure or timeout.</summary>
    public async Task<IReadOnlyList<DiscoveredModel>> FetchModelsAsync(CancellationToken ct = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.Value.Executable,
            Arguments = "list --format json",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
            startInfo.WorkingDirectory = programFiles;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DefaultTimeout);
        var token = timeout.Token;

        Process? process = null;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start the OpenCode CLI.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
            var stderrTask = process.StandardError.ReadToEndAsync(token);
            await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(token)).ConfigureAwait(false);

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"OpenCode CLI exited with code {process.ExitCode}: {stderrTask.Result}");

            return ParseModels(stdoutTask.Result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            KillTree(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            throw new TimeoutException("OpenCode CLI model list timed out.");
        }
        catch
        {
            KillTree(process);
            throw;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void KillTree(Process? process)
    {
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort; the process may already have exited.
        }
    }

    /// <summary>Parses the JSON list printed by the OpenCode CLI into discovered models.</summary>
    public static List<DiscoveredModel> ParseModels(string jsonBody)
    {
        var models = new List<DiscoveredModel>();

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                array = doc.RootElement;
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("models", out var nested)
                && nested.ValueKind == JsonValueKind.Array)
                array = nested;
            else
                return models;

            foreach (var el in array.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var text = el.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        models.Add(FreeModel(text));
                    continue;
                }

                if (el.ValueKind != JsonValueKind.Object)
                    continue;

                var modelName = GetString(el, "model") ?? GetString(el, "id") ?? GetString(el, "name");
                if (string.IsNullOrWhiteSpace(modelName))
                    continue;

                var displayName = GetString(el, "name") ?? modelName;
                var isFree = GetBool(el, "free") ?? GetBool(el, "isFree") ?? true;
                var supportsTools = GetBool(el, "tools") == true
                    || GetBool(el, "supportsTools") == true
                    || HasArrayProperty(el, "tools")
                    || ArrayContains(el, "capabilities", "tools");
                var supportsReasoning = GetBool(el, "reasoning") == true
                    || GetBool(el, "supportsReasoning") == true
                    || HasArrayProperty(el, "reasoning")
                    || ArrayContains(el, "capabilities", "reasoning")
                    || ArrayContains(el, "capabilities", "thinking");

                models.Add(new DiscoveredModel
                {
                    Provider = "opencode",
                    Model = modelName,
                    Name = displayName,
                    ContextTokens = GetInt(el, "context_length") ?? GetInt(el, "context")
                        ?? GetInt(el, "contextTokens") ?? GetInt(el, "maxContextTokens"),
                    IsFree = isFree,
                    SupportsTools = supportsTools,
                    SupportsReasoning = supportsReasoning,
                    InputPerMillion = isFree ? 0m : null,
                    OutputPerMillion = isFree ? 0m : null,
                });
            }
        }
        catch (JsonException)
        {
            // Malformed JSON; return what we have
        }

        return models;
    }

    private static DiscoveredModel FreeModel(string model) => new()
    {
        Provider = "opencode",
        Model = model,
        Name = model,
        IsFree = true,
        SupportsTools = false,
        SupportsReasoning = false,
        InputPerMillion = 0m,
        OutputPerMillion = 0m,
    };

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
