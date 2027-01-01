using System.Globalization;
using System.Net;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// Who may talk to the server. Loopback connections addressed to a loopback name need nothing. Everything else is
/// refused unless remote mode is on (<c>Capataz:Remote:Listen</c>) and the request carries a valid access of
/// <see cref="RemoteGrants"/>: a token as <c>Authorization: Bearer</c>, or the session cookie the Web UI gets from
/// <c>/?token=...</c>.
/// </summary>
public static class RemoteAccess
{
    public const string CookieName = "capataz_token";
    public const string QueryName = "token";
    private static readonly TimeSpan RevocationCheck = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Anti DNS-rebinding: a rebound hostname resolves to 127.0.0.1 but keeps its own Host header, so a loopback
    /// connection with a foreign Host is answered 421 unless it carries the token (a local reverse proxy does; a page
    /// in a browser cannot). Connections from other machines only exist in remote mode and always need the token.
    /// </summary>
    public static IApplicationBuilder UseAccessGuard(this IApplicationBuilder app)
    {
        var options = app.ApplicationServices.GetRequiredService<IOptions<CapatazOptions>>().Value;
        var remote = options.Remote;
        var a2a = options.A2A;
        var fleet = options.Fleet;
        var grants = app.ApplicationServices.GetRequiredService<RemoteGrants>();
        var limiter = app.ApplicationServices.GetRequiredService<RemoteLimiter>();
        var time = app.ApplicationServices.GetRequiredService<TimeProvider>();
        return app.Use(async (context, next) =>
        {
            // Before the loopback shortcut: a page in the user's browser reaches loopback too.
            if (RequestOrigin.IsCrossSite(context))
            {
                await Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden, title: "Forbidden.",
                    detail: "Esta ação não pode ser pedida a partir de outro site.").ExecuteAsync(context);
                return;
            }

            var address = context.Connection.RemoteIpAddress;
            // The in-memory test server has no address; real connections always do.
            var fromLoopback = address is null || IPAddress.IsLoopback(address);
            if (fromLoopback && IsLoopbackHost(context.Request.Host.Host))
            {
                await next(context);
                return;
            }

            if (!remote.Enabled)
            {
                context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                return;
            }

            // The A2A agent card is public: it is where a client learns that the rest asks for a token.
            if (a2a.Enabled && IsAgentCard(context.Request))
            {
                await next(context);
                return;
            }

            // Usage data of another installation: the endpoint checks its own token.
            if (fleet.Receive && FleetEndpoints.IsIngest(context.Request))
            {
                if (limiter.Take($"fleet {address}", RemoteLimiter.WritesPerAddress) is { } later)
                    await TooManyAsync(context, later);
                else
                    await next(context);
                return;
            }

            // The Web UI takes the token once in the address, trades it for a session of its own and drops it from the URL.
            if (HttpMethods.IsGet(context.Request.Method) && context.Request.Query.TryGetValue(QueryName, out var fromQuery))
            {
                var given = fromQuery.ToString();
                if (!grants.Accepts(given))
                    await RefuseOrSlowDownAsync(context);
                // It writes to the disk, so it counts as a change.
                else if (limiter.Take($"write {address}", RemoteLimiter.WritesPerAddress) is { } later)
                    await TooManyAsync(context, later);
                else if (grants.OpenSession(given, address?.ToString(), context.Request.Cookies[CookieName]) is { } session)
                {
                    SetCookie(context, session.Secret, session.Grant.ExpiresAt - time.GetUtcNow());
                    RedirectWithoutToken(context);
                }
                else
                    await RefuseOrSlowDownAsync(context);
                return;
            }

            if (Presented(context.Request) is { } presented && grants.Accepts(presented))
            {
                AuditTrail.AcceptedWith(context, presented);
                if (IsWrite(context.Request)
                    && (limiter.Take($"write {address}", RemoteLimiter.WritesPerAddress)
                        ?? limiter.Take($"token {AuditLog.TokenId(presented)}", RemoteLimiter.WritesPerToken)) is { } wait)
                {
                    await TooManyAsync(context, wait);
                    return;
                }
                using var watch = AbortWhenRevoked(context, grants, presented, time);
                await next(context);
                return;
            }

            await RefuseOrSlowDownAsync(context);

            // The right token always passes, whatever the failures: a tab left with an old cookie must not lock its owner out.
            Task RefuseOrSlowDownAsync(HttpContext refused) =>
                !fromLoopback && limiter.Take($"refused {address}", RemoteLimiter.FailuresPerMinute) is { } wait
                    ? TooManyAsync(refused, wait)
                    : RefuseAsync(refused, fromLoopback);
        });
    }

    /// <summary>Closes a connection that outlives its access, revoked or expired: an event stream is checked only when it opens.</summary>
    public static IDisposable AbortWhenRevoked(HttpContext context, RemoteGrants grants, string presented, TimeProvider time) =>
        time.CreateTimer(_ =>
        {
            if (!grants.Accepts(presented))
                context.Abort();
        }, null, RevocationCheck, RevocationCheck);

    private static bool IsWrite(HttpRequest request) =>
        !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method);

    private static Task TooManyAsync(HttpContext context, TimeSpan wait)
    {
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests, title: "Too many requests.",
            detail: "Too many requests from another machine. Wait the seconds in Retry-After and try again.").ExecuteAsync(context);
    }

    private static bool IsAgentCard(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && request.Path.Value is A2aEndpoints.CardPath or A2aEndpoints.LegacyCardPath;

    internal static bool IsLoopbackHost(string host) =>
        host is "127.0.0.1" or "[::1]" or "::1"
        || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Bearer token of the request, else its cookie; null when neither is there.</summary>
    private static string? Presented(HttpRequest request) =>
        Bearer(request) ?? (request.Cookies.TryGetValue(CookieName, out var cookie) ? cookie : null);

    internal static string? Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null;
    }

    private static void SetCookie(HttpContext context, string value, TimeSpan lifetime) =>
        context.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = "/",
            MaxAge = lifetime,
            IsEssential = true,
        });

    private static void RedirectWithoutToken(HttpContext context)
    {
        var rest = context.Request.Query
            .Where(p => !string.Equals(p.Key, QueryName, StringComparison.Ordinal))
            .SelectMany(p => p.Value.Select(v => new KeyValuePair<string, string?>(p.Key, v)));
        var location = $"{context.Request.PathBase}{context.Request.Path}{QueryString.Create(rest)}";
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = location.Length == 0 ? "/" : location;
        // The token was in the URL: keep it out of caches and of the Referer of whatever the page loads next.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static Task RefuseAsync(HttpContext context, bool fromLoopback)
    {
        if (fromLoopback)
        {
            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return Task.CompletedTask;
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsync(
            "Unauthorized. Send the access token as 'Authorization: Bearer <token>', or open /?token=<token> once in the "
            + "browser. On the server machine, 'capataz remote token' prints it.\n");
    }

    /// <summary>
    /// Parses <c>Capataz:Remote:Listen</c>: <c>address:port</c> with an IPv4 address, a bracketed IPv6 address or
    /// <c>*</c> (any IPv4 address). Host names are refused: the server binds addresses, not names.
    /// </summary>
    public static IPEndPoint ParseListen(string value)
    {
        var text = value.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            text = text["http://".Length..].TrimEnd('/');
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            throw new InvalidOperationException($"Capataz:Remote:Listen '{value}' must be address:port, e.g. 0.0.0.0:5317.");
        var host = text[..colon];
        if (host == "*")
            return new IPEndPoint(IPAddress.Any, port);
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        if (!IPAddress.TryParse(host, out var address))
            throw new InvalidOperationException(
                $"Capataz:Remote:Listen '{value}': '{host}' is not an IP address (use 0.0.0.0, [::] or the address of an interface).");
        return new IPEndPoint(address, port);
    }

    /// <summary>
    /// The endpoints Kestrel listens on: the loopback port, plus the remote one when set. A wildcard on the same port
    /// already covers loopback, and binding both would fail.
    /// </summary>
    public static IReadOnlyList<IPEndPoint> Endpoints(int loopbackPort, string? remoteListen)
    {
        var loopback = new IPEndPoint(IPAddress.Loopback, loopbackPort);
        if (string.IsNullOrWhiteSpace(remoteListen))
            return [loopback];
        var remote = ParseListen(remoteListen);
        var covers = remote.Port == loopbackPort
                     && (remote.Address.Equals(IPAddress.Any) || remote.Address.Equals(IPAddress.IPv6Any) || remote.Equals(loopback));
        return covers ? [remote] : [loopback, remote];
    }
}
