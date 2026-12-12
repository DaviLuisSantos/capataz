using System.Net;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Config;
using Microsoft.Extensions.Logging;

namespace Capataz.Server;

/// <summary>
/// <c>POST /admin/update</c>: starts the detached updater for this checkout and install folder. The updater publishes
/// first and only then stops this server, so the server keeps serving during the build and a failed publish leaves it
/// running. Loopback only, like the other configuration writes.
/// </summary>
public static class UpdateEndpoints
{
    public static IEndpointRouteBuilder MapUpdateEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/admin/update", Update);
        return app;
    }

    private static IResult Update(
        HttpContext context, ServerRestart restart, LayerSnapshot layers, IConfiguration configuration,
        DataPaths paths, ILoggerFactory loggers, bool whenIdle = true, string? repo = null, string? installDir = null)
    {
        if (!IsLocal(context))
            return Forbidden();
        if (IsCrossSite(context))
            return CrossSiteForbidden();
        if (!OperatingSystem.IsWindows())
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "Update is Windows only.",
                detail: "The updater publishes win-x64 with a PowerShell script.");

        var configuredRepo = configuration[$"{CapatazOptions.Section}:Update:Repository"];
        var configuredInstall = configuration[$"{CapatazOptions.Section}:Update:InstallDirectory"];
        if (!Updater.TryResolve(
                configuredRepo, configuredInstall, layers.BaseSource.RepoRoot, paths.Root,
                out var target, out var error))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Update target not found.", detail: error);
        if (!Updater.IsSameFolder(repo, target.Repo) || !Updater.IsSameFolder(installDir, target.InstallDir))
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Update target differs from the server's.",
                detail: $"This server updates from {target.Repo} into {target.InstallDir}. To change it, set "
                    + "Capataz:Update:Repository or Capataz:Update:InstallDirectory, or run the script of the other checkout.");

        var logger = loggers.CreateLogger("Capataz.Update");
        var result = restart.RequestUpdate(whenIdle, () =>
        {
            var started = Updater.Launch(target, paths.Root, out var launchError);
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

    /// <summary>A browser marks a request from another site with <c>Sec-Fetch-Site</c> other than same-origin or none.</summary>
    private static bool IsCrossSite(HttpContext context)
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
        Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Atualizar só é permitido a partir da própria máquina.");
}
