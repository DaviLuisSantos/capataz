using System.Diagnostics;
using System.Reflection;
using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Config;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Persistence;

namespace Capataz.Server;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", Health);
        app.MapPost("/admin/stop", Stop);
        app.MapGet("/backup", (DataBackup backup) => new BackupListing(backup.List(), backup.LastAttempt()));
        app.MapPost("/backup", Backup);
        return app;
    }

    private static IResult Backup(DataBackup backup, ILogger<DataBackup> logger)
    {
        try { return Results.Ok(backup.Create()); }
        catch (Exception ex)
        {
            logger.LogWarning("Backup failed ({Error})", ex.GetType().Name);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private static HealthInfo Health(JobRunnerHost jobs, JobAdmission admission, ConfigState config, LayerSnapshot startup, DataPaths paths)
    {
        var asm = typeof(AdminEndpoints).Assembly;
        var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? asm.GetName().Version?.ToString()
                      ?? "unknown";
        // Drop the "+commit" build metadata.
        var plus = version.IndexOf('+');
        if (plus >= 0)
            version = version[..plus];
        var serverBytes = Process.GetCurrentProcess().WorkingSet64;
        var workers = ActiveProcessRegistry.SnapshotMemory();
        long workersBytes = 0;
        foreach (var w in workers)
            workersBytes += w.Bytes;
        var (sysTotal, sysAvail) = ConcurrencyPlanner.SystemMemoryBytes();
        return new HealthInfo(
            "ok",
            version,
            Environment.ProcessId,
            serverBytes,
            workersBytes,
            serverBytes + workersBytes,
            sysTotal,
            sysAvail,
            workers,
            admission.Active(jobs),
            config.IsRestartPending(startup, paths));
    }

    private static IResult Stop(IHostApplicationLifetime lifetime)
    {
        // Let the 202 reach the client before the host starts shutting down.
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            lifetime.StopApplication();
        });
        return Results.Accepted();
    }
}
