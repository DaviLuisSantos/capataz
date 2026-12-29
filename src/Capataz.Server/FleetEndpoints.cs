using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Fleet;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>The central installation's side: it takes the events of the others and says which ones it knows.</summary>
public static class FleetEndpoints
{
    public const string IngestPath = "/" + FleetSender.Path;

    /// <summary>More than a sender puts in one batch.</summary>
    private const int MaxEvents = 5000;

    public static IEndpointRouteBuilder MapFleetEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/fleet", GetAsync);
        app.MapPost(IngestPath, ReceiveAsync);
        return app;
    }

    /// <summary>
    /// The one request that is let in from other machines without the remote token: it carries a token of its own, checked in
    /// <see cref="ReceiveAsync"/>, that opens nothing else.
    /// </summary>
    public static bool IsIngest(HttpRequest request) => HttpMethods.IsPost(request.Method) && request.Path == IngestPath;

    private static async Task<IResult> GetAsync(
        FleetStore store, FleetSendService sender, Installation installation, IOptions<CapatazOptions> options, CancellationToken ct) =>
        Results.Ok(new FleetStatus(installation, options.Value.Fleet.Receive, await store.ListAsync(ct), sender.State));

    private static async Task<IResult> ReceiveAsync(
        HttpContext context, FleetStore store, FleetToken token, Installation installation, IOptions<CapatazOptions> options,
        ILogger<FleetStore> logger, CancellationToken ct)
    {
        if (!options.Value.Fleet.Receive)
            return Results.NotFound();
        // Before the body is read, and from loopback too.
        if (!token.Matches(RemoteAccess.Bearer(context.Request)))
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized.",
                detail: "Send the token printed by 'capataz remote fleet-token' on this machine.");
        }

        FleetBatch? batch;
        try
        {
            batch = await context.Request.ReadFromJsonAsync<FleetBatch>(CapatazJson.Options, ct);
        }
        catch (System.Text.Json.JsonException)
        {
            batch = null;
        }
        if (batch is not { Installation: { Version: { Length: <= 60 }, Name: { Length: > 0 and <= InstallationIdentity.MaxNameLength } } from, Events: { Count: <= MaxEvents } events }
            || !InstallationIdentity.IsId(from.Id) || batch.Upto is { Id: < 0 } or { Key.Length: > 200 })
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a valid batch.");
        if (from.Id == installation.Id)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "This is the same installation.");

        var readable = events.Where(e => e is { TaskId.Length: > 0 and <= 200, Type: not null } && FleetReducer.IsReadable(e)).ToList();
        if (readable.Count < events.Count)
            logger.LogWarning("{Count} events of {Installation} ({Version}) were not understood and were left out",
                events.Count - readable.Count, from.Name, from.Version);
        return Results.Ok(await store.AppendAsync(batch with { Events = readable }, ct));
    }
}
