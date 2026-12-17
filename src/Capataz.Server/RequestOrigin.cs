namespace Capataz.Server;

/// <summary>
/// Tells a request a page of another site made from one the Web UI, a CLI or a script made. Without it a page open in the
/// user's browser could fire the POSTs that carry no body (and so no content type to force a preflight) at the local server.
/// </summary>
internal static class RequestOrigin
{
    /// <summary>
    /// True when a state-changing request (any method but GET, HEAD and OPTIONS) comes from another site. With
    /// <c>Sec-Fetch-Site</c> only <c>same-origin</c> and <c>none</c> pass. Without it (a browser reaching the server over
    /// plain HTTP from another machine does not send it) an <c>Origin</c> must have the same host and port as <c>Host</c>,
    /// and <c>null</c> is refused. A request with neither header (CLI, MCP, scripts) passes.
    /// </summary>
    public static bool IsCrossSite(HttpContext context)
    {
        var request = context.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            return false;

        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site.Count > 0)
        {
            var value = site[0];
            return !string.Equals(value, "same-origin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(value, "none", StringComparison.OrdinalIgnoreCase);
        }

        if (!request.Headers.TryGetValue("Origin", out var origins) || origins.Count == 0)
            return false;
        return !SameHostAndPort(origins[0], request);
    }

    private static bool SameHostAndPort(string? origin, HttpRequest request)
    {
        if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;
        if (!request.Host.HasValue || string.IsNullOrEmpty(request.Host.Host))
            return false;

        var hostPort = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        var originHost = uri.Host.Trim('[', ']');
        var requestHost = request.Host.Host.Trim('[', ']');
        return string.Equals(originHost, requestHost, StringComparison.OrdinalIgnoreCase) && uri.Port == hostPort;
    }
}
