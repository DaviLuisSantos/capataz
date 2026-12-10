using System.Diagnostics;
using System.Reflection;
using Capataz.Core.Api;

namespace Capataz.Server;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", Health);
        app.MapPost("/admin/stop", Stop);
        return app;
    }

    private static HealthInfo Health()
    {
        var asm = typeof(AdminEndpoints).Assembly;
        var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? asm.GetName().Version?.ToString()
                      ?? "unknown";
        // Drop the "+commit" build metadata.
        var plus = version.IndexOf('+');
        if (plus >= 0)
            version = version[..plus];
        return new HealthInfo("ok", version, Environment.ProcessId, Process.GetCurrentProcess().WorkingSet64);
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
