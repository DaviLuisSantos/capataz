using System.Collections.Concurrent;
using System.Net.Sockets;

namespace Capataz.Core.Workers;

/// <summary>
/// Tells whether the host behind an MCP server answers a TCP connection, so a chat can leave out a server that is down
/// instead of waiting for the connection timeout of the worker. Only http/sse servers with a URL and stdio servers that
/// run `ssh` are checked; any other server is taken as reachable. The result of each host:port is kept for 30 seconds.
/// </summary>
public sealed class McpReachability
{
    public const int ConnectTimeoutMs = 1500;
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> SshOptionsWithValue = new(StringComparer.Ordinal)
    {
        "-o", "-p", "-i", "-l", "-F", "-J", "-L", "-R", "-D", "-E", "-c", "-m", "-b", "-e", "-S", "-W", "-w", "-O", "-Q",
    };

    private readonly TimeProvider _time;
    private readonly Func<string, int, CancellationToken, Task<bool>> _connect;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, bool Reachable)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public McpReachability(TimeProvider time) : this(time, TcpConnectAsync)
    {
    }

    /// <param name="connect">Opens a connection to host and port; true when it was accepted. Replaceable for tests.</param>
    public McpReachability(TimeProvider time, Func<string, int, CancellationToken, Task<bool>> connect)
    {
        _time = time;
        _connect = connect;
    }

    public async Task<bool> IsReachableAsync(ResolvedMcpServer server, CancellationToken ct)
    {
        var target = TargetOf(server);
        if (target is null)
            return true;
        var (host, port) = target.Value;
        var key = $"{host}:{port}";
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && hit.Expires > now)
            return hit.Reachable;

        bool reachable;
        try
        {
            reachable = await _connect(host, port, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            reachable = false;
        }
        _cache[key] = (_time.GetUtcNow() + CacheTtl, reachable);
        return reachable;
    }

    /// <summary>The host and port to probe, or null when the server is not checked or its address cannot be read.</summary>
    public static (string Host, int Port)? TargetOf(ResolvedMcpServer server)
    {
        var type = server.Type?.Trim() ?? "";
        if (type.Equals("stdio", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(server.Command)
                || !Path.GetFileNameWithoutExtension(server.Command.Trim().Replace('\\', '/').Split('/')[^1])
                    .Equals("ssh", StringComparison.OrdinalIgnoreCase))
                return null;
            return server.Args is null ? null : SshTarget(server.Args);
        }
        if ((type.Equals("http", StringComparison.OrdinalIgnoreCase) || type.Equals("sse", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(server.Url)
            && Uri.TryCreate(server.Url.Trim(), UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Host))
        {
            var port = uri.Port > 0 ? uri.Port : uri.Scheme == Uri.UriSchemeHttps ? 443 : 80;
            return (uri.Host, port);
        }
        return null;
    }

    /// <summary>The host and port ssh would connect to, or null when no destination is found in the arguments.</summary>
    public static (string Host, int Port)? SshTarget(IReadOnlyList<string> args)
    {
        string? destination = null;
        int? port = null;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.IsNullOrEmpty(arg))
                continue;
            if (arg[0] == '-' && arg.Length > 1)
            {
                var name = arg[..2];
                if (!SshOptionsWithValue.Contains(name))
                    continue;
                string? value;
                if (arg.Length > 2)
                    value = arg[2..];
                else if (i + 1 < args.Count)
                    value = args[++i];
                else
                    break;
                if (name == "-p" && int.TryParse(value.Trim(), out var p))
                    port = p;
                else if (name == "-o")
                {
                    var eq = value.IndexOfAny(['=', ' ']);
                    if (eq > 0 && value[..eq].Trim().Equals("Port", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(value[(eq + 1)..].Trim(), out var op))
                        port = op;
                }
                continue;
            }
            destination = arg;
            break;
        }
        if (destination is null)
            return null;

        var host = destination[(destination.LastIndexOf('@') + 1)..];
        if (host.StartsWith('[') && host.IndexOf(']') is var close and > 0)
            host = host[1..close];
        if (string.IsNullOrWhiteSpace(host))
            return null;
        return (host, port is > 0 and <= 65535 ? port.Value : 22);
    }

    private static async Task<bool> TcpConnectAsync(string host, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeoutMs);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
