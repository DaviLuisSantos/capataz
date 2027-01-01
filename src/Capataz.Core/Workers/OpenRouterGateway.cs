using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core.Contracts;
using Capataz.Core.Privacy;

namespace Capataz.Core.Workers;

/// <summary>
/// A local HTTP address that stands in for OpenRouter to the CLIs that call it on their own. Each request to a free model
/// takes a slot of the account's per-minute limit first, and waits for one when the minute is full, so parallel runs never
/// add up to a 429. It listens only on this machine and stores no key: the caller's own Authorization header goes on.
/// </summary>
/// <remarks>
/// A free model that goes silent is cut, and what will not work by asking again is answered as 422: the SDK of the CLIs
/// repeats a 429 or a 5xx without end, but not that one.
/// </remarks>
public sealed class OpenRouterGateway(
    IFreeQuotaTracker quota, TimeProvider time, OpenRouterOptions options, IModelQuarantine quarantine, HttpClient? http = null) : IDisposable
{
    private const string Provider = "openrouter";

    /// <summary>The longest a request is held before failing over instead of sitting silent.</summary>
    private static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(60);

    /// <summary>OpenRouter takes at most this many models in <c>models</c>.</summary>
    private const int MaxModels = 3;

    /// <summary>The hosts behind OpenRouter: this many failures in the window leave one out for a while.</summary>
    private const int SubProviderFailures = 2;
    private static readonly TimeSpan SubProviderWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SubProviderQuarantine = TimeSpan.FromMinutes(15);

    /// <summary>The recent failures of a host and until when it is left out.</summary>
    private sealed class SubProviderState
    {
        public List<DateTimeOffset> Failures { get; } = [];
        public DateTimeOffset QuarantinedUntil { get; set; }
    }

    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Content-Length", "Content-Type", "Accept-Encoding", "Transfer-Encoding", "Expect", "Keep-Alive",
    };

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string _upstream = options.BaseUrl.Trim().TrimEnd('/');
    private readonly ConcurrentDictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SubProviderState> _subProviders = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private HttpListener? _listener;
    private string _address = "";

    /// <summary>The requests of one run: its own address, and what to tell the run while one of them waits for a slot.</summary>
    public sealed class Lane : IDisposable
    {
        private readonly OpenRouterGateway _owner;
        private readonly string _id;
        private readonly CancellationTokenSource _closed = new();
        private int _waiting;
        private int _requests;
        private int _rateLimitHits;
        private int _errors;
        private int _stalls;

        internal void RecordRequest() => Interlocked.Increment(ref _requests);

        internal void RecordStall()
        {
            Interlocked.Increment(ref _errors);
            Interlocked.Increment(ref _stalls);
        }

        internal void RecordError(bool rateLimited = false)
        {
            Interlocked.Increment(ref _errors);
            if (rateLimited)
                Interlocked.Increment(ref _rateLimitHits);
        }

        public ApiCallMetrics Snapshot() => new(Volatile.Read(ref _requests),
            RateLimitHits: Volatile.Read(ref _rateLimitHits), Errors: Volatile.Read(ref _errors), Stalls: Volatile.Read(ref _stalls));

        internal Lane(OpenRouterGateway owner, string id, Func<TimeSpan?, ValueTask> onWait)
        {
            Scope = FreeCallContext.Current;
            _owner = owner;
            _id = id;
            OnWait = onWait;
            Closed = _closed.Token;
        }

        internal FreeCallContext? Scope { get; }

        /// <summary>What the free calls of the job took from this run, under its control of them.</summary>
        internal FreeLimits Limits { get; } = new();

        /// <summary>The job used its calls of the account: no other free model of OpenRouter can answer it, but other jobs may still call them.</summary>
        internal bool Capped { get; set; }

        /// <summary>The models the run may use: its requests arrive outside its flow.</summary>
        internal Func<string, bool> MayUse { get; } = DataScope.ModelFilter("opencode");
        public string BaseUrl => $"{_owner._address}{_id}";

        /// <summary>A request of this run is being held, so the silence of the CLI is not the model's.</summary>
        public bool Waiting => Volatile.Read(ref _waiting) > 0;

        internal CancellationToken Closed { get; }
        internal Func<TimeSpan?, ValueTask> OnWait { get; }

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
    /// <returns>Null when this machine lets no local address be opened: the run then calls OpenRouter directly, uncounted.</returns>
    public Lane? Open(Func<TimeSpan?, ValueTask> onWait)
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
        return _lanes[id] = new Lane(this, id, onWait);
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

        using var callContext = lane.Scope?.Enter();
        if (lane.Scope?.Paused == true)
        {
            context.Response.Abort();
            return;
        }
        var model = ModelOf(body);
        var free = OpenRouterLimits.IsFreeModel(model);
        if (free && await TakeSlotAsync(lane, model!).ConfigureAwait(false) is { } refusal)
        {
            await RefuseSlotAsync(context, lane, model!, refusal).ConfigureAwait(false);
            return;
        }

        var routed = free ? Route(body, model!, lane.MayUse) : new Routed(body, [], [], false);
        if (await SendAsync(context, lane, path, model, free, routed).ConfigureAwait(false))
            return;
        // Leaving a host out left the model without any: it goes again with all of them, in a slot of its own.
        ForgiveSubProviders(routed.Ignored);
        if (await TakeSlotAsync(lane, model!).ConfigureAwait(false) is { } full)
        {
            await RefuseSlotAsync(context, lane, model!, full).ConfigureAwait(false);
            return;
        }
        await SendAsync(context, lane, path, model, free, routed with { Body = body, Ignored = [], Models = [] }).ConfigureAwait(false);
    }

    private Task RefuseSlotAsync(HttpListenerContext context, Lane lane, string model, string refusal)
    {
        if (lane.Scope is { Enforcing: true } calls)
        {
            calls.LocalRefusal();
            lane.Limits.Add(new FreeLimit($"OpenRouter gateway quota: {refusal}", quota.GetSnapshot(Provider, model).CooldownUntil));
        }
        return AbortAsync(context, refusal);
    }

    /// <returns>False when nothing was answered because the hosts left out were the only ones of the model.</returns>
    private async Task<bool> SendAsync(HttpListenerContext context, Lane lane, string path, string? model, bool free, Routed routed)
    {
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), _upstream + path);
        if (routed.Body.Length > 0)
        {
            request.Content = new ByteArrayContent(routed.Body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType ?? "application/json");
        }
        foreach (var name in context.Request.Headers.AllKeys)
            if (name is not null && !NotForwarded.Contains(name))
                request.Headers.TryAddWithoutValidation(name, context.Request.Headers[name]);

        // Only a stream shows whether the model is alive: an answer in one piece may take long and be fine.
        using var limits = free && routed.Stream && options.SseInterTokenTimeoutSeconds > 0
            ? new SseWatch.Limits(options.SseFirstTokenTimeoutSeconds, options.SseInterTokenTimeoutSeconds, time, lane.Closed)
            : null;
        HttpResponseMessage response;
        try
        {
            response = await FreeCallContext.SendAsync(_http, request, HttpCompletionOption.ResponseHeadersRead,
                limits?.Token ?? lane.Closed, Provider, model!, quota, free, lane.RecordRequest).ConfigureAwait(false);
        }
        catch (FreeCallContext.Refused refused) when (refused.Limit is not null)
        {
            // Not said as the daily limit of OpenRouter, which would leave its models out for every job.
            lane.Limits.Add(refused.Limit);
            lane.Capped = true;
            await AbortAsync(context, $"the job used up its free calls ({refused.Limit.Detail})").ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            // Sent or not, the slot is spent, and the request counts for the day.
            var stalled = limits is { Expired: true } && !lane.Closed.IsCancellationRequested;
            if (stalled)
                lane.RecordStall();
            else if (ex is not FreeCallContext.Refused)
                lane.RecordError();
            if (free && ex is not FreeCallContext.Refused)
                quota.RecordAttempt(Provider, model, 0, rateLimited: false, dailyExhausted: false);
            if (lane.Scope?.Paused == true)
            {
                context.Response.Abort();
                return true;
            }
            if (stalled)
            {
                await AbortAsync(context, Silent(model, limits!.Stall())).ConfigureAwait(false);
                return true;
            }
            if (ex is not HttpRequestException)
                throw;
            await AnswerAsync(context, 502, $"openrouter did not answer: {ex.Message}").ConfigureAwait(false);
            return true;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
                return await RefusedAsync(context, lane, model, free, routed, response, status).ConfigureAwait(false);
            if (free && ServerSentEvents.IsStream(response))
            {
                await StreamAsync(context, lane, model!, routed, response, limits).ConfigureAwait(false);
                return true;
            }

            await using var source = await response.Content.ReadAsStreamAsync(lane.Closed).ConfigureAwait(false);
            if (free)
            {
                // In one piece: the answer names the model that gave it.
                using var whole = new MemoryStream();
                await source.CopyToAsync(whole, lane.Closed).ConfigureAwait(false);
                Settle(model!, routed, ModelOf(whole.ToArray()));
                CopyHeaders(context, response);
                context.Response.Close(whole.ToArray(), willBlock: false);
                return true;
            }

            CopyHeaders(context, response);
            context.Response.SendChunked = true;
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await source.ReadAsync(chunk, lane.Closed).ConfigureAwait(false)) > 0)
                await WriteAsync(context, chunk.AsMemory(0, read), lane.Closed).ConfigureAwait(false);
            context.Response.Close();
            return true;
        }
    }

    private async Task<bool> RefusedAsync(HttpListenerContext context, Lane lane, string? model, bool free, Routed routed,
        HttpResponseMessage response, int status)
    {
        var limited = status == 429;
        lane.RecordError(limited);
        var error = await response.Content.ReadAsByteArrayAsync(lane.Closed).ConfigureAwait(false);
        var said = Encoding.UTF8.GetString(error);
        if (free)
        {
            var daily = limited && OpenRouterLimits.SaysDailyFreeLimit(said);
            var seconds = OpenRouterClient.RetrySeconds(response, time.GetUtcNow());
            quota.RecordAttempt(Provider, model, 0, limited, daily, cooldownSeconds: limited && !daily ? seconds : null);
            var (message, host) = ErrorOf(said);
            if (limited && !daily)
                NoteSubProviderFailure(host);
            if (limited && lane.Scope?.Enforcing == true)
            {
                // The CLI would ask again, and each try spends one of the few calls of the job.
                lane.Limits.AddRateLimit(Provider, model!,
                    daily ? quota.GetSnapshot(Provider, model).ResetsAt : time.GetUtcNow().AddSeconds(seconds));
                await AbortAsync(context, $"HTTP 429: {message ?? "rate limited"}").ConfigureAwait(false);
                return true;
            }
            if (status == 404)
            {
                if (routed.Ignored.Count > 0)
                    return false;
                await AbortAsync(context, $"no endpoints found: {model}: {message ?? "HTTP 404"}").ConfigureAwait(false);
                return true;
            }
        }
        CopyHeaders(context, response);
        context.Response.Close(error, willBlock: false);
        return true;
    }

    /// <summary>
    /// Passes the stream on. The status waits for the first real event: until then a model that froze can still be answered
    /// with an error, and afterwards only the stream itself can say it.
    /// </summary>
    private async Task StreamAsync(HttpListenerContext context, Lane lane, string model, Routed routed,
        HttpResponseMessage response, SseWatch.Limits? given)
    {
        // Without a limit configured, or for a request that did not say it wanted a stream, there is no silence to watch.
        using var unlimited = given is null ? new SseWatch.Limits(0, 0, time, lane.Closed) : null;
        var limits = given ?? unlimited!;
        using var held = new MemoryStream();
        var open = false;
        var settled = false;
        string? answered = null;
        string? host = null;

        async Task OpenAsync()
        {
            CopyHeaders(context, response);
            context.Response.SendChunked = true;
            open = true;
            await WriteAsync(context, held.ToArray(), lane.Closed).ConfigureAwait(false);
        }

        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(lane.Closed).ConfigureAwait(false);
            await foreach (var line in SseWatch.ReadAsync(source, limits, lane.Closed).ConfigureAwait(false))
            {
                answered ??= line.Model;
                host = line.Provider ?? host;
                if (line.Error is { } error)
                {
                    lane.RecordError();
                    if (CodeOf(error) is 429 or >= 500)
                        NoteSubProviderFailure(HostOf(error) ?? host);
                }
                if (line.Real && !settled)
                {
                    settled = true;
                    Settle(model, routed, answered);
                }
                if (open)
                {
                    await WriteAsync(context, line.Bytes, lane.Closed).ConfigureAwait(false);
                    continue;
                }
                held.Write(line.Bytes);
                if (line.Real)
                    await OpenAsync().ConfigureAwait(false);
            }
            if (!open)
                await OpenAsync().ConfigureAwait(false);
        }
        catch (SseWatch.Stalled stall)
        {
            lane.RecordStall();
            NoteSubProviderFailure(host);
            var message = Silent(answered ?? model, stall);
            if (!open)
            {
                await AbortAsync(context, message).ConfigureAwait(false);
                return;
            }
            // No [DONE] after it: the answer that was cut must not look finished.
            await WriteAsync(context, Encoding.UTF8.GetBytes(
                $"\n\ndata: {JsonSerializer.Serialize(new { error = new { message, code = AbortCode } })}\n\n"), lane.Closed)
                .ConfigureAwait(false);
        }
        finally
        {
            if (!settled)
                Settle(model, routed, answered);
        }
        context.Response.Close();
    }

    /// <summary>Said as an outage, which the run reads as "try another model".</summary>
    private static string Silent(string? model, SseWatch.Stalled stall) => stall.Started
        ? $"service unavailable: {model} stopped answering for {stall.Limit.TotalSeconds:F0}s"
        : $"service unavailable: {model} sent nothing for {stall.Limit.TotalSeconds:F0}s";

    private static void CopyHeaders(HttpListenerContext context, HttpResponseMessage response)
    {
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType is { } type)
            context.Response.ContentType = type.ToString();
        if (response.Headers.TryGetValues("Retry-After", out var retryAfter))
            context.Response.Headers["Retry-After"] = retryAfter.First();
    }

    private static async Task WriteAsync(HttpListenerContext context, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await context.Response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await context.Response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>What goes to OpenRouter instead of the request of the CLI.</summary>
    /// <param name="Ignored">The hosts this gateway left out of it.</param>
    /// <param name="Models">The models that may answer, when this gateway named them.</param>
    private sealed record Routed(byte[] Body, IReadOnlyList<string> Ignored, IReadOnlyList<string> Models, bool Stream);

    /// <summary>Adds to a request to a free model the hosts to avoid and the models that may take its place.</summary>
    private Routed Route(byte[] body, string model, Func<string, bool> mayUse)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }
        if (root is null)
            return new Routed(body, [], [], false);

        var stream = root["stream"] is JsonValue wanted && wanted.TryGetValue<bool>(out var yes) && yes;
        var now = time.GetUtcNow();
        var ignored = _subProviders.Where(s => { lock (s.Value) return s.Value.QuarantinedUntil > now; })
            .Select(s => s.Key).Order(StringComparer.Ordinal).ToList();
        if (root["provider"] is null)
        {
            var provider = new JsonObject { ["sort"] = "throughput", ["allow_fallbacks"] = true };
            if (ignored.Count > 0)
                provider["ignore"] = new JsonArray([.. ignored.Select(i => (JsonNode)i)]);
            root["provider"] = provider;
        }
        else if (root["provider"] is JsonObject given && given["ignore"] is null && ignored.Count > 0)
        {
            given["ignore"] = new JsonArray([.. ignored.Select(i => (JsonNode)i)]);
        }
        else
        {
            ignored = [];
        }

        List<string> models = [];
        if (root["models"] is null)
        {
            var others = options.FallbackModels
                .Select(m => m.Trim())
                .Where(m => OpenRouterLimits.IsFreeModel(m) && !string.Equals(m, model, StringComparison.OrdinalIgnoreCase)
                    && mayUse($"openrouter/{m}")
                    && !quarantine.IsQuarantined(Provider, m, now) && quota.CanAccept(Provider, m).Allowed)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxModels - 1).ToList();
            if (others.Count > 0)
            {
                models = [model, .. others];
                root["models"] = new JsonArray([.. models.Select(m => (JsonNode)m)]);
            }
        }
        return new Routed(JsonSerializer.SerializeToUtf8Bytes(root), ignored, models, stream);
    }

    /// <summary>Counts the request on the model that answered it, which with <c>models</c> may not be the one asked for.</summary>
    private void Settle(string requested, Routed routed, string? answered)
    {
        static string Bare(string model) =>
            model.EndsWith(":free", StringComparison.OrdinalIgnoreCase) ? model[..^5] : model;
        var other = answered is null ? null : routed.Models.Skip(1)
            .FirstOrDefault(m => string.Equals(Bare(m), Bare(answered), StringComparison.OrdinalIgnoreCase));
        if (other is not null)
            quota.ReleaseUnsent(Provider, requested);
        quota.RecordAttempt(Provider, other ?? requested, 0, rateLimited: false, dailyExhausted: false);
    }

    private void NoteSubProviderFailure(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        // OpenRouter answers with the name of the host ("Google AI Studio") and takes its slug ("google-ai-studio").
        var state = _subProviders.GetOrAdd(name.Trim().ToLowerInvariant().Replace(' ', '-'), _ => new SubProviderState());
        var now = time.GetUtcNow();
        lock (state)
        {
            state.Failures.RemoveAll(at => now - at > SubProviderWindow);
            state.Failures.Add(now);
            if (state.Failures.Count < SubProviderFailures)
                return;
            state.Failures.Clear();
            state.QuarantinedUntil = now + SubProviderQuarantine;
        }
    }

    private void ForgiveSubProviders(IReadOnlyList<string> names)
    {
        foreach (var name in names)
            _subProviders.TryRemove(name, out _);
    }

    /// <summary>The message of an error answer and the host it came from.</summary>
    private static (string? Message, string? Host) ErrorOf(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("error", out var error))
                return (null, null);
            if (error.ValueKind == JsonValueKind.String)
                return (error.GetString(), null);
            return (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String ? message.GetString() : null, HostOf(error));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? HostOf(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty("metadata", out var metadata)
        && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("provider_name", out var name)
        && name.ValueKind == JsonValueKind.String ? name.GetString() : null;

    private static int CodeOf(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code)
        && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) ? number : 0;

    /// <summary>
    /// Null once the request may go. Only a full minute is waited out: a model cooling down after a 429 is refused at once,
    /// so the run moves on to another one.
    /// </summary>
    internal async Task<string?> TakeSlotAsync(Lane lane, string model)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            var gate = quota.TryStart(Provider, model);
            if (gate.Allowed)
                return null;
            var wait = FreeQuotaPacing.WaitOf(gate, time);
            if (gate.Paced && wait is { } hold && time.GetElapsedTime(started) + hold <= MaxHold + TimeSpan.FromMilliseconds(100))
            {
                await lane.HoldAsync(hold, time).ConfigureAwait(false);
                continue;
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

    private const string AbortCode = "capataz_abort";

    /// <summary>
    /// The answer to what asking again does not solve. OpenCode was seen repeating a 429 for as long as it runs and ending at
    /// once on this status (1.14.22).
    /// </summary>
    private static Task AbortAsync(HttpListenerContext context, string message) => AnswerAsync(context, 422, message, AbortCode);

    private static Task AnswerAsync(HttpListenerContext context, int status, string message, string? code = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Close(JsonSerializer.SerializeToUtf8Bytes(new { error = new { message, code = (object?)code ?? status } }), willBlock: false);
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
