using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace Capataz.Core.Verification;

/// <summary>The browser refused a command, or the connection to it was lost.</summary>
public sealed class CdpException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The smallest client of the Chrome DevTools Protocol: commands with their answers, and events.</summary>
public sealed class CdpClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly Action<string, string?, JsonElement> _onEvent;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly Task _reading;
    private int _lastId;

    private CdpClient(ClientWebSocket socket, Action<string, string?, JsonElement> onEvent)
    {
        _socket = socket;
        _onEvent = onEvent;
        _reading = Task.Run(ReadAsync);
    }

    /// <param name="onEvent">Receives the method, the session and the parameters of each event, one at a time.</param>
    public static async Task<CdpClient> ConnectAsync(Uri endpoint, Action<string, string?, JsonElement> onEvent, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        // The browser is on this machine: a system proxy has no business in between.
        socket.Options.Proxy = null;
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new CdpClient(socket, onEvent);
    }

    /// <summary>Sends a command and waits for its result.</summary>
    public async Task<JsonElement> SendAsync(string method, object? parameters = null, string? sessionId = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _lastId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            if (_closed.IsCancellationRequested)
                throw new CdpException("the browser connection is closed");

            var message = new Dictionary<string, object?> { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new { } };
            if (sessionId is not null)
                message["sessionId"] = sessionId;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);

            await _send.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Not cancellable: a send cut in the middle would take the whole connection with it.
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _send.Release();
            }

            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new CdpException("the browser connection was lost", ex);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync().ConfigureAwait(false);
        await _reading.ConfigureAwait(false);
        _socket.Dispose();
        _send.Dispose();
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var received = await _socket.ReceiveAsync(buffer.AsMemory(), _closed.Token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                    break;
                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                    continue;
                Dispatch(message.GetBuffer().AsMemory(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            // The connection is over, whatever the reason: the commands still waiting learn it below.
        }
        finally
        {
            // Marked before failing what waits, so a command that arrives in between sees it.
            await _closed.CancelAsync().ConfigureAwait(false);
            foreach (var waiting in _pending.Values)
                waiting.TrySetException(new CdpException("the browser connection was lost"));
        }
    }

    private void Dispatch(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("id", out var id) && id.TryGetInt32(out var number))
        {
            if (!_pending.TryGetValue(number, out var answer))
                return;
            if (root.TryGetProperty("error", out var error))
                answer.TrySetException(new CdpException(
                    error.TryGetProperty("message", out var said) ? said.GetString() ?? error.ToString() : error.ToString()));
            else
                answer.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
        }
        else if (root.TryGetProperty("method", out var method) && method.GetString() is { } name)
        {
            _onEvent(name, root.TryGetProperty("sessionId", out var session) ? session.GetString() : null,
                root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default);
        }
    }
}
