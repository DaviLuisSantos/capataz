using Capataz.Core;
using Capataz.Core.Budget;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

/// <summary>Body of <c>POST /usage/meters/test</c>: a meter as it is in the settings form, saved or not.</summary>
public sealed record UsageMeterTestRequest(string? Name, UsageMeterOptions? Meter);

public static class UsageEndpoints
{
    public static IEndpointRouteBuilder MapUsageEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/usage", async (UsageCatalog catalog, CancellationToken ct) => Results.Ok(await catalog.GetAsync(ct)));
        app.MapPost("/usage/meters/test", TestMeterAsync);
        return app;
    }

    /// <summary>
    /// Reads the meter once, now. It reaches an address or runs a command the request names, so it is accepted from this
    /// machine only and never from a page of another site. A failed reading comes back in the entry's <c>error</c>.
    /// </summary>
    private static async Task<IResult> TestMeterAsync(
        HttpContext context, [FromBody] UsageMeterTestRequest? request, UsageMeters meters, CancellationToken ct)
    {
        if (!ConfigEndpoints.IsLocal(context))
            return Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Testar um medidor só é permitido a partir da própria máquina.");
        if (ConfigEndpoints.IsCrossSite(context))
            return Results.Problem(statusCode: 403, title: "Forbidden.", detail: "Esta ação não pode ser pedida a partir de outro site.");
        if (request?.Meter is not { } meter)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["meter"] = ["O medidor é obrigatório."] });

        var name = string.IsNullOrWhiteSpace(request.Name) ? "medidor" : request.Name.Trim();
        return Results.Ok(await meters.ReadAsync(name, meter, ct));
    }
}
