using System.Net;
using Capataz.Core.Persistence;
using Microsoft.AspNetCore.Routing;

namespace Capataz.Server;

/// <summary>Writes the sensitive actions asked over HTTP to the <see cref="AuditLog"/>, also the refused ones.</summary>
public static class AuditTrail
{
    private static readonly object MarkKey = new();
    private static readonly object TokenKey = new();

    private static readonly Dictionary<string, string> Actions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["POST /jobs/{id}/merge"] = "job.merge",
        ["POST /jobs/{id}/discard"] = "job.discard",
        ["POST /jobs/{id}/pr"] = "job.pr",
        ["PUT /config/machine"] = "config.machine",
        ["PUT /config/base"] = "config.base",
        ["POST /config/machine/prune"] = "config.machine",
        ["POST /config/apply"] = "config.apply",
        ["POST /config/keys/{provider}"] = "config.key",
        ["GET /config/openrouter/callback"] = "config.key",
        ["PUT /ui/project"] = "config.project",
        ["POST /admin/stop"] = "server.stop",
        ["POST /admin/update"] = "server.update",
    };

    private sealed record Marked(string Action, string Target, string Result);

    /// <summary>Goes before the access guard, to see what it refuses.</summary>
    public static IApplicationBuilder UseAuditTrail(this IApplicationBuilder app)
    {
        var log = app.ApplicationServices.GetRequiredService<AuditLog>();
        var limiter = app.ApplicationServices.GetRequiredService<RemoteLimiter>();
        var time = app.ApplicationServices.GetRequiredService<TimeProvider>();
        var logger = app.ApplicationServices.GetRequiredService<ILogger<AuditLog>>();
        return app.Use(async (context, next) =>
        {
            // Read now: an error handler further on takes the endpoint off the request.
            var action = ActionOf(context);
            var target = action is null ? null : TargetOf(context);
            var threw = true;
            try
            {
                await next(context);
                threw = false;
            }
            finally
            {
                var status = context.Response.StatusCode;
                var mark = context.Items.TryGetValue(MarkKey, out var m) ? (Marked)m! : null;
                if (mark is not null)
                    (action, target) = (mark.Action, mark.Target);
                var origin = OriginOf(context);
                // One line per minute for a caller over the limit: a flood must not push the rest out of the file.
                if (action is not null
                    && (status != StatusCodes.Status429TooManyRequests || limiter.Take("audit " + origin, 1) is null))
                {
                    var result = mark?.Result ?? (threw || status >= 500 ? "failed" : status >= 400 ? "refused" : "done");
                    try
                    {
                        log.Append(new AuditEntry(time.GetUtcNow(), action, target, origin, context.Items[TokenKey] as string, result, status));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not record {Action} in {File}", action, log.FilePath);
                    }
                }
            }
        });
    }

    /// <summary>Records an action only the endpoint can tell, such as what a local Git request did.</summary>
    public static void Mark(HttpContext context, string action, string target, bool refused) =>
        context.Items[MarkKey] = new Marked(action, target, refused ? "refused" : "done");

    /// <summary>The token the request was accepted with.</summary>
    internal static void AcceptedWith(HttpContext context, string token) => context.Items[TokenKey] = AuditLog.TokenId(token);

    private static string? ActionOf(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint)
            return null;
        if (HttpMethods.IsDelete(context.Request.Method))
            return "delete";
        return Actions.GetValueOrDefault($"{context.Request.Method} /{endpoint.RoutePattern.RawText?.Trim('/')}");
    }

    /// <summary>The address for a deletion, which says of what; the ids in it for the others.</summary>
    private static string? TargetOf(HttpContext context)
    {
        var text = HttpMethods.IsDelete(context.Request.Method)
            ? context.Request.Path.Value
            : string.Join('/', context.Request.RouteValues.Values);
        return string.IsNullOrEmpty(text) ? null : text.Length > 200 ? text[..200] : text;
    }

    private static string OriginOf(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && !IPAddress.IsLoopback(address) ? address.ToString() : "local";
}
