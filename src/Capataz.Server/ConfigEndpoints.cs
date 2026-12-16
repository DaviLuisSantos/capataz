using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Capataz.Core;
using Capataz.Core.Config;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

/// <summary>What the server remembers about configuration edits since it started.</summary>
public sealed class ConfigState
{
    private volatile bool _pendingRestart;

    /// <summary>A config file was written after startup: the running server still uses the old values.</summary>
    public bool PendingRestart
    {
        get => _pendingRestart;
        set => _pendingRestart = value;
    }

    /// <summary><see cref="PendingRestart"/>, or a config file edited by hand: its content is no longer what the server started with.</summary>
    public bool IsRestartPending(LayerSnapshot startup, DataPaths paths) =>
        PendingRestart
        || Differs(Path.Combine(paths.Root, LayeredConfig.MachineFileName), startup.Machine)
        || (startup.BaseSource.FilePath is { } file && Differs(file, startup.Base));

    /// <summary>Compares the content, not the timestamp: a file saved again without changes needs no restart.</summary>
    private static bool Differs(string path, JsonObject startup)
    {
        try
        {
            return !JsonNode.DeepEquals(ConfigFileWriter.ReadLayer(path), startup);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or ArgumentException)
        {
            // The server started with a readable file, so a broken one (ArgumentException: a repeated key) was edited since.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked for a moment by whoever is saving it: the next call tells.
            return false;
        }
    }
}

/// <summary>The view of <see cref="ConfigView"/> after a save of the base, with the git diff of the file.</summary>
public sealed record ConfigBaseView(
    IReadOnlyList<ConfigField> Fields, string? BasePath, string BaseOrigin, string? BaseError, bool BaseDirty, bool PendingRestart,
    string? Diff, string? DataDirectory = null, string? MachinePath = null);

/// <summary>The paths <c>POST /config/machine/prune</c> took out of the machine file.</summary>
public sealed record ConfigPruneResult(IReadOnlyList<string> Removed);

/// <summary>
/// The settings screen's API (/config): the layers as fields, edits of the machine file or of the repo base, and the
/// removal of exceptions that repeat the base. Writes are accepted from this machine only; no response carries a secret.
/// </summary>
public static class ConfigEndpoints
{
    public static IEndpointRouteBuilder MapConfigEndpoints(this IEndpointRouteBuilder app)
    {
        var config = app.MapGroup("/config");
        config.MapGet("", GetConfig);
        config.MapGet("/effective", GetEffective);
        config.MapGet("/capabilities", (MachineCapabilities capabilities) => Results.Ok(capabilities));
        config.MapPut("/machine", PutMachine);
        config.MapPut("/base", PutBase);
        config.MapPost("/machine/prune", PruneMachine);
        config.MapPost("/apply", Apply);
        return app;
    }

    private static IResult Apply(
        HttpContext context, ServerRestart restart, ConfigState state, LayerSnapshot startup, DataPaths paths, bool whenIdle = true)
    {
        if (!IsLocal(context))
            return Forbidden();
        if (IsCrossSite(context))
            return CrossSiteForbidden();

        // This server stops once the replacement is launched, so a file that fails its startup would leave none running.
        if (StartupProblem(startup, paths) is { } problem)
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "O servidor não foi reiniciado: a configuração é inválida.", detail: problem);

        var result = restart.Request(whenIdle);
        // Only a started replacement makes the pending edits take effect; on a failed launch this server keeps running with the old ones.
        if (result.Status == "restarting")
            state.PendingRestart = false;
        return result.Status == "launch_failed"
            ? Results.Json(result, statusCode: StatusCodes.Status500InternalServerError)
            : Results.Ok(result);
    }

    private static IResult GetConfig(
        LayerSnapshot startup, IConfiguration configuration, DataPaths paths, ConfigState state, StartupSources sources)
    {
        var current = Current(startup, paths);
        return Results.Ok(BuildView(startup, current, configuration, paths, state, sources));
    }

    /// <summary>Every key the server uses with the layer that decides it; secrets are masked and only the Capataz section is listed.</summary>
    private static IResult GetEffective(LayerSnapshot startup, StartupSources sources, DataPaths paths)
    {
        var current = Current(startup, paths);
        var prefix = CapatazOptions.Section + ":";
        var entries = EffectiveConfig
            .Build(CodeDefaults.Build(), current, sources.Env, sources.Cli, ConfigSchema.IsSecretPath)
            .Where(e => e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(e => new { path = e.Path, value = e.Value, origin = e.Origin })
            .ToList();
        var source = current.BaseSource;
        return Results.Ok(new
        {
            entries,
            baseSource = new { origin = source.Origin, filePath = source.FilePath, error = source.Error },
        });
    }

    private static IResult PutMachine(
        HttpContext context, [FromBody] ConfigPatch? patch, LayerSnapshot startup, IConfiguration configuration, DataPaths paths, StartupSources sources,
        ConfigState state, TimeProvider time)
    {
        if (!IsLocal(context))
            return Forbidden();
        if (patch is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["patch"] = ["O corpo é obrigatório."] });

        var current = Current(startup, paths);
        var machine = ConfigFileWriter.ApplyPatch(current.Machine, patch);
        if (Validate(patch, current.Base, current.Detected, machine) is { Count: > 0 } errors)
            return Results.ValidationProblem(errors);

        ConfigFileWriter.Write(MachinePath(paths), machine, time);
        state.PendingRestart = true;
        return Results.Ok(BuildView(startup, current with { Machine = machine }, configuration, paths, state, sources));
    }

    private static IResult PutBase(
        HttpContext context, [FromBody] ConfigPatch? patch, LayerSnapshot startup, IConfiguration configuration, DataPaths paths, StartupSources sources,
        ConfigState state, TimeProvider time)
    {
        if (!IsLocal(context))
            return Forbidden();
        if (patch is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["patch"] = ["O corpo é obrigatório."] });

        var current = Current(startup, paths);
        var source = current.BaseSource;
        if (source.Origin != "repo" || source.FilePath is not { } file)
            return Results.Problem(
                statusCode: 409, title: "Conflict.",
                detail: "A base só pode ser editada quando o servidor roda a partir de um repositório (config/base.json).");

        var baseLayer = ConfigFileWriter.ApplyPatch(current.Base, patch);
        if (Validate(patch, baseLayer, current.Detected, current.Machine) is { Count: > 0 } errors)
            return Results.ValidationProblem(errors);

        // git already versions this file, so no backup copy is left in the repository.
        ConfigFileWriter.Write(file, baseLayer, time, backup: false);
        state.PendingRestart = true;

        var written = current with { Base = baseLayer };
        var view = BuildView(startup, written, configuration, paths, state, sources);
        var diff = source.RepoRoot is { } repo ? Git(repo, "diff", "--", "config/base.json") : null;
        return Results.Ok(new ConfigBaseView(
            view.Fields, view.BasePath, view.BaseOrigin, view.BaseError, view.BaseDirty, view.PendingRestart, diff,
            view.DataDirectory, view.MachinePath));
    }

    private static IResult PruneMachine(
        HttpContext context, MachineCapabilities capabilities, LayerSnapshot startup, DataPaths paths, ConfigState state,
        TimeProvider time)
    {
        if (!IsLocal(context))
            return Forbidden();
        if (IsCrossSite(context))
            return CrossSiteForbidden();

        var current = Current(startup, paths);
        // What the machine would get without its file: the base plus what detection says with no exceptions at all.
        var detected = DetectedLayer.Build(current.Base, new JsonObject(), capabilities);
        var lower = ConfigLayers.Merge(current.Base, detected);
        var (pruned, removed) = ConfigFileWriter.Prune(current.Machine, lower);
        if (removed.Count > 0)
        {
            ConfigFileWriter.Write(MachinePath(paths), pruned, time);
            state.PendingRestart = true;
        }
        return Results.Ok(new ConfigPruneResult(removed));
    }

    // ---- layers ----

    private static string MachinePath(DataPaths paths) => Path.Combine(paths.Root, LayeredConfig.MachineFileName);

    /// <summary>The layers as the files are now: the machine file and the base file are read again, detection stays as at startup.</summary>
    private static LayerSnapshot Current(LayerSnapshot startup, DataPaths paths)
    {
        var current = startup;
        try
        {
            current = current with { Machine = ConfigFileWriter.ReadLayer(MachinePath(paths)) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            // An unreadable file keeps what the server started with.
        }
        if (startup.BaseSource.FilePath is { } file && File.Exists(file))
        {
            try
            {
                current = current with { Base = ConfigFileWriter.ReadLayer(file) };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
            }
        }
        return current;
    }

    private static ConfigView BuildView(
        LayerSnapshot startup, LayerSnapshot current, IConfiguration configuration, DataPaths paths, ConfigState state, StartupSources sources) =>
        new(
            ConfigSchema.Describe(current, configuration, startup, sources.Env, sources.Cli),
            current.BaseSource.FilePath,
            current.BaseSource.Origin,
            current.BaseSource.Error,
            IsBaseDirty(current.BaseSource),
            state.IsRestartPending(startup, paths),
            paths.Root,
            MachinePath(paths));

    private static bool IsBaseDirty(BaseConfigSource source) =>
        source.Origin == "repo" && source.RepoRoot is { } repo
        && !string.IsNullOrWhiteSpace(Git(repo, "status", "--porcelain", "--", "config/base.json"));

    // ---- validation ----

    /// <summary>
    /// The errors of the patch on the layers it would produce, by field; empty when it is fine. Each value must fit its key,
    /// the provider lists may only name known providers, and the merged result must bind to <see cref="CapatazOptions"/>.
    /// </summary>
    private static Dictionary<string, string[]> Validate(ConfigPatch patch, JsonObject baseLayer, JsonObject detected, JsonObject machine)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (patch.Set is not null)
        {
            foreach (var (path, value) in patch.Set)
                if (ConfigSchema.CheckValue(path, value) is { } problem)
                    errors[path] = [problem];
        }
        if (errors.Count > 0)
            return errors;

        var merged = ConfigLayers.Merge(ConfigLayers.Merge(baseLayer, detected), machine);
        foreach (var path in ConfigSchema.ProviderListPaths)
        {
            if (Find(merged, [CapatazOptions.Section, .. path.Split('.')]) is not JsonArray list)
                continue;
            var unknown = list
                .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "null")
                .Where(name => !ConfigSchema.ProviderChoices.Contains(name, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (unknown.Count > 0)
                errors[path] =
                [
                    $"Provedor desconhecido: {string.Join(", ", unknown.Select(u => $"'{u}'"))}. Opções: {string.Join(", ", ConfigSchema.ProviderChoices)}.",
                ];
        }
        if (errors.Count > 0)
            return errors;

        if (BindProblem(merged) is { } message)
            errors[FieldOf(message)] = [message];
        return errors;
    }

    /// <summary>Why the merged layers do not bind to <see cref="CapatazOptions"/>; null when they do.</summary>
    private static string? BindProblem(JsonObject merged)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(merged.ToJsonString()));
            var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
            var section = configuration.GetSection(CapatazOptions.Section);
            var options = new CapatazOptions();
            section.Bind(options);
            ConfiguredLists.Apply(options, section);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Why a server started with the files as they are now would fail: the machine file does not parse, or a value does not
    /// fit its option. Null when it would start. An unreadable base is not a problem: startup falls back to the embedded copy.
    /// </summary>
    private static string? StartupProblem(LayerSnapshot startup, DataPaths paths)
    {
        var path = MachinePath(paths);
        try
        {
            ConfigFileWriter.ReadLayer(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            return $"{path}: {ex.Message}";
        }
        try
        {
            var current = Current(startup, paths);
            var merged = ConfigLayers.Merge(ConfigLayers.Merge(current.Base, current.Detected), current.Machine);
            return BindProblem(merged) is { } problem ? $"{path}: {problem}" : null;
        }
        catch (ArgumentException ex)
        {
            // A key written twice parses, and only fails when the object is read.
            return $"{path}: {ex.Message}";
        }
    }

    /// <summary>The dotted path a binder error names ("... at 'Capataz:Lead:ExplorerTrialRate' ..."); "config" when it names none.</summary>
    private static string FieldOf(string message)
    {
        const string marker = "at '";
        var start = message.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return "config";
        start += marker.Length;
        var end = message.IndexOf('\'', start);
        if (end < 0)
            return "config";
        var key = message[start..end];
        var prefix = CapatazOptions.Section + ":";
        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            key = key[prefix.Length..];
        return key.Replace(':', '.');
    }

    private static JsonNode? Find(JsonObject root, IReadOnlyList<string> path)
    {
        JsonNode? node = root;
        foreach (var key in path)
        {
            if (node is not JsonObject obj)
                return null;
            node = obj.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
            if (node is null)
                return null;
        }
        return node;
    }

    // ---- access ----

    internal static bool IsLocal(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);

    /// <summary>
    /// A request a browser marks as coming from another site (<c>Sec-Fetch-Site</c> other than same-origin or none). The POSTs
    /// without a body carry no content type to force a preflight, so a page on another site could otherwise trigger them.
    /// </summary>
    internal static bool IsCrossSite(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue("Sec-Fetch-Site", out var values) || values.Count == 0)
            return false;
        var site = values[0];
        return !string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(site, "none", StringComparison.OrdinalIgnoreCase);
    }

    private static IResult CrossSiteForbidden() =>
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Esta ação não pode ser pedida a partir de outro site.");

    private static IResult Forbidden() =>
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Alterar a configuração só é permitido a partir da própria máquina.");

    // ---- git ----

    /// <summary>The output of <c>git -C repo ...</c>; null when git is missing, fails to start or takes too long.</summary>
    private static string? Git(string repo, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            info.ArgumentList.Add("-C");
            info.ArgumentList.Add(repo);
            foreach (var arg in args)
                info.ArgumentList.Add(arg);

            using var process = Process.Start(info);
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            _ = error.GetAwaiter().GetResult();
            return output.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
