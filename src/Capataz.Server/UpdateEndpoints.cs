using System.Net;
using Capataz.Cli;
using Capataz.Cli.Install;
using Capataz.Core;
using Capataz.Core.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// <c>POST /admin/update</c>: starts the detached updater for this checkout and install folder, or, without a checkout,
/// the installed package's own script (<c>Update-Capataz.ps1</c> / <c>install.sh</c>), which downloads the latest release.
/// The updater publishes (or downloads and checks) first and only then stops this server, so the server keeps serving
/// during the build and a failed publish leaves it running. Loopback only, like the other configuration writes.
/// </summary>
public static class UpdateEndpoints
{
    public static IEndpointRouteBuilder MapUpdateEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/admin/update", Update);
        app.MapGet("/admin/update/available", (UpdateStatusStore store, IOptionsMonitor<CapatazOptions> options) =>
            store.Snapshot(options.CurrentValue.Update.Channel));
        return app;
    }

    private static IResult Update(
        HttpContext context, ServerRestart restart, LayerSnapshot layers, IConfiguration configuration,
        DataPaths paths, ILoggerFactory loggers, IOptionsMonitor<CapatazOptions> options, bool whenIdle = true, string? repo = null,
        string? installDir = null, string? channel = null, string? version = null, bool rollback = false, bool force = false)
    {
        if (!IsLocal(context))
            return Forbidden();

        var configuredRepo = configuration[$"{CapatazOptions.Section}:Update:Repository"];
        var configuredInstall = configuration[$"{CapatazOptions.Section}:Update:InstallDirectory"];
        if (!Updater.TryResolve(
                configuredRepo, configuredInstall, layers.BaseSource.RepoRoot, paths.Root,
                out var target, out var error, binaryDirectory: Path.GetDirectoryName(Environment.ProcessPath)))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Update target not found.", detail: error);
        if (!target.IsPackage && !OperatingSystem.IsWindows())
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "Update from a checkout is Windows only.",
                detail: "The updater publishes win-x64 with a PowerShell script. Install the release package to update with install.sh.");
        if (!Updater.IsSameFolder(repo, target.Repo) || !Updater.IsSameFolder(installDir, target.InstallDir))
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Update target differs from the server's.",
                detail: $"This server updates {(target.IsPackage ? "the installed package" : target.Repo)} in {target.InstallDir}. To change it, set "
                    + "Capataz:Update:Repository or Capataz:Update:InstallDirectory, or run the script of the other checkout.");

        var logger = loggers.CreateLogger("Capataz.Update");
        var requestedChannel = string.IsNullOrWhiteSpace(channel) ? options.CurrentValue.Update.Channel : channel.Trim().ToLowerInvariant();
        if (requestedChannel is not (UpdateChannel.Stable or UpdateChannel.Beta))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown update channel.", detail: "Use stable or beta.");
        var serverUrl = $"http://127.0.0.1:{context.Connection.LocalPort}";
        var result = restart.RequestUpdate(whenIdle, () =>
        {
            var started = Updater.Launch(
                target, paths.Root, out var launchError, serverUrl, requestedChannel, string.IsNullOrWhiteSpace(version) ? null : version, rollback,
                // Not waiting for the jobs (--now) means interrupting them: without force the updater would cancel.
                force || !whenIdle);
            if (!started)
                logger.LogWarning("The update did not start: {Error}", launchError);
            return started;
        });
        return result.Status == "launch_failed"
            ? Results.Json(result, statusCode: StatusCodes.Status500InternalServerError)
            : Results.Ok(result);
    }

    private static bool IsLocal(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);

    private static IResult Forbidden() =>
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Atualizar só é permitido a partir da própria máquina.");
}
