using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>
/// A local HTTP address that stands in for OpenRouter to the CLIs that call it on their own. Each request to a free model
/// takes a slot of the account's per-minute limit first, and waits for one when the minute is full, so parallel runs never
/// add up to a 429. It listens only on this machine and stores no key: the caller's own Authorization header goes on.
/// </summary>
public sealed class OpenRouterGateway(IFreeQuotaTracker quota, TimeProvider time, string upstream, HttpClient? http = null) : IDisposable
{
    private const string Provider = "openrouter";

    /// <summary>The longest a request is held, its retries included: past one full minute the run is better off with another model.</summary>
    private static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Content-Length", "Content-Type", "Accept-Encoding", "Transfer-Encoding", "Expect", "Keep-Alive",
    };

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string _upstream = upstream.Trim().TrimEnd('/');
    private readonly ConcurrentDictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private HttpListener? _listener;
    private string _address = "";

    /// <summary>The requests of one run: its own address, and what to tell the run while one of them waits for a slot.</summary>
    public sealed class Lane : IDisposable
    {
        private readonly OpenRouterGateway _owner;
        private readonly string _id;
        private readonly CancellationTokenSource _closed = new();
        private readonly TimeSpan? _timeLimit;
        private readonly long _opened;
        private readonly object _slotGate = new();
        private long? _waitingSince;
        private int _waiting;
        private volatile bool _refused;

        internal Lane(OpenRouterGateway owner, string id, Func<TimeSpan?, ValueTask> onWait, TimeSpan? timeLimit, long opened)
        {
            _owner = owner;
            _id = id;
            _timeLimit = timeLimit;
            _opened = opened;
            OnWait = onWait;
            Closed = _closed.Token;
        }

        public string BaseUrl => $"{_owner._address}{_id}";

        /// <summary>A request of this run is being held, so the silence of the CLI is not the model's.</summary>
        public bool Waiting => Volatile.Read(ref _waiting) > 0;

        /// <summary>A request was refused because the per-minute limit would not clear in time, not by OpenRouter.</summary>
        public bool Refused => _refused;

        internal CancellationToken Closed { get; }
        internal Func<TimeSpan?, ValueTask> OnWait { get; }

        /// <summary>Since when this run has gone without a slot: a CLI that retries a refused request does not get a new wait.</summary>
        internal long WaitingSince(long now)
        {
            lock (_slotGate)
                return _waitingSince ??= now;
        }

        internal void GotSlot()
        {
            lock (_slotGate)
                _waitingSince = null;
        }

        internal void Refuse() => _refused = true;

        /// <summary>How much longer a request waiting since <paramref name="since"/> may be held: never past the end of the run.</summary>
        internal TimeSpan HoldLeft(long since, TimeProvider time)
        {
            var hold = MaxHold - time.GetElapsedTime(since);
            return _timeLimit is { } limit && limit - time.GetElapsedTime(_opened) is var run && run < hold ? run : hold;
        }

        internal async Task HoldAsync(TimeSpan wait, TimeProvider time)
        {
            Interlocked.Increment(ref _waiting);
            try
            {
                await OnWait(wait).ConfigureAwait(false);
                await Task.Delay(wait, time, Closed).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
            }
            await OnWait(null).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _owner._lanes.TryRemove(_id, out _);
            _closed.Cancel();
        }
    }

    /// <param name="onWait">Called with the time a request will be held, and with null when it goes on.</param>
    /// <param name="timeLimit">What is left of the run's time: a request whose slot comes later is refused at once.</param>
    /// <returns>Null when this machine lets no local address be opened: the run then calls OpenRouter directly, uncounted.</returns>
    public Lane? Open(Func<TimeSpan?, ValueTask> onWait, TimeSpan? timeLimit = null)
    {
        try
        {
            EnsureListening();
        }
        catch (Exception ex) when (ex is HttpListenerException or SocketException or PlatformNotSupportedException)
        {
            return null;
        }
        var id = Guid.NewGuid().ToString("n");
        return _lanes[id] = new Lane(this, id, onWait, timeLimit, time.GetTimestamp());
    }

    /// <summary>The model would be refused now for more than a full minute: cooling down after a 429, or out for the day.</summary>
    public bool Refuses(string model) =>
        OpenRouterLimits.IsFreeModel(model) && quota.CanAccept(Provider, model) is { Allowed: false, Paced: false };

    private void EnsureListening()
    {
        lock (_gate)
        {
            if (_listener is not null)
                return;
            for (var attempt = 0; ; attempt++)
            {
                var address = $"http://127.0.0.1:{FreePort()}/";
                var listener = new HttpListener();
                listener.Prefixes.Add(address);
                try
                {
                    listener.Start();
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                    listener.Close(); // another process took the port in between
                    continue;
                }
                _address = address;
                _listener = listener;
                _ = AcceptAsync(listener);
                return;
            }
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private async Task AcceptAsync(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                if (!listener.IsListening)
                    return;
                continue;
            }
            _ = ServeAsync(context);
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        try
        {
            // /<lane>/<path of the API>
            var path = context.Request.Url!.AbsolutePath.TrimStart('/');
            var slash = path.IndexOf('/');
            if (slash < 0 || !_lanes.TryGetValue(path[..slash], out var lane))
            {
                await AnswerAsync(context, 404, "unknown run").ConfigureAwait(false);
                return;
            }
            await ForwardAsync(context, lane, path[slash..] + context.Request.Url.Query).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The run ended or its CLI hung up: there is nobody left to answer.
            try { context.Response.Abort(); } catch (Exception) { }
        }
    }

    private async Task ForwardAsync(HttpListenerContext context, Lane lane, string path)
    {
        byte[] body;
        using (var buffer = new MemoryStream())
        {
            await context.Request.InputStream.CopyToAsync(buffer, lane.Closed).ConfigureAwait(false);
            body = buffer.ToArray();
        }

        var model = ModelOf(body);
        var free = OpenRouterLimits.IsFreeModel(model);
        if (free && await TakeSlotAsync(lane, model!).ConfigureAwait(false) is { } refusal)
        {
            await AnswerAsync(context, 429, refusal).ConfigureAwait(false);
            return;
        }

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), _upstream + path);
        if (body.Length > 0)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType ?? "application/json");
        }
        foreach (var name in context.Request.Headers.AllKeys)
            if (name is not null && !NotForwarded.Contains(name))
                request.Headers.TryAddWithoutValidation(name, context.Request.Headers[name]);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lane.Closed).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Sent or not, the slot is spent, and the request counts for the day.
            if (free)
                quota.RecordAttempt(Provider, model, 0, rateLimited: false, dailyExhausted: false);
            if (ex is not HttpRequestException)
                throw;
            await AnswerAsync(context, 502, $"openrouter did not answer: {ex.Message}").ConfigureAwait(false);
            return;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            byte[]? error = null;
            if (!response.IsSuccessStatusCode)
                error = await response.Content.ReadAsByteArrayAsync(lane.Closed).ConfigureAwait(false);
            if (free)
            {
                var limited = status == 429;
                var daily = limited && OpenRouterLimits.SaysDailyFreeLimit(Encoding.UTF8.GetString(error!));
                quota.RecordAttempt(Provider, model, 0, limited, daily, cooldownSeconds: limited && !daily ? 60 : null);
            }

            context.Response.StatusCode = status;
            if (response.Content.Headers.ContentType is { } type)
                context.Response.ContentType = type.ToString();
            if (response.Headers.TryGetValues("Retry-After", out var retryAfter))
                context.Response.Headers["Retry-After"] = retryAfter.First();
            if (error is not null)
            {
                context.Response.Close(error, willBlock: false);
                return;
            }

            context.Response.SendChunked = true;
            await using var source = await response.Content.ReadAsStreamAsync(lane.Closed).ConfigureAwait(false);
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await source.ReadAsync(chunk, lane.Closed).ConfigureAwait(false)) > 0)
            {
                await context.Response.OutputStream.WriteAsync(chunk.AsMemory(0, read), lane.Closed).ConfigureAwait(false);
                await context.Response.OutputStream.FlushAsync(lane.Closed).ConfigureAwait(false);
            }
            context.Response.Close();
        }
    }

    /// <summary>
    /// Null once the request may go. Only a full minute is waited out: a model cooling down after a 429 is refused at once,
    /// so the run moves on to another one, and so is a request whose slot comes after <see cref="MaxHold"/> or the end of the run.
    /// </summary>
    private async Task<string?> TakeSlotAsync(Lane lane, string model)
    {
        var since = lane.WaitingSince(time.GetTimestamp());
        while (true)
        {
            var gate = quota.TryStart(Provider, model);
            if (gate.Allowed)
            {
                lane.GotSlot();
                return null;
            }
            var wait = FreeQuotaPacing.WaitOf(gate, time);
            if (gate.Paced && wait is { } hold)
            {
                var left = lane.HoldLeft(since, time);
                // Compared without the margin WaitOf adds: a minute that has just filled up takes exactly MaxHold to clear.
                if (left > TimeSpan.Zero && gate.RetryAt - time.GetUtcNow() <= left)
                {
                    await lane.HoldAsync(hold < left ? hold : left, time).ConfigureAwait(false);
                    continue;
                }
                lane.Refuse();
            }
            // Said in OpenRouter's own words, which the run already knows how to read.
            return wait is null
                ? $"Rate limit exceeded: free-models-per-day ({gate.Reason})"
                : $"Rate limit exceeded: {gate.Reason}";
        }
    }

    private static string? ModelOf(byte[] body)
    {
        if (body.Length == 0)
            return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                    ? model.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Task AnswerAsync(HttpListenerContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Close(JsonSerializer.SerializeToUtf8Bytes(new { error = new { message, code = status } }), willBlock: false);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _listener?.Close();
            _listener = null;
        }
        foreach (var lane in _lanes.Values)
            lane.Dispose();
    }
}
