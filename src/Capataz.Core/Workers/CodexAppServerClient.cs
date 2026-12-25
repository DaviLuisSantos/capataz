using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Workers;

/// <summary>Outcome of one turn run through <see cref="CodexAppServerClient"/>.</summary>
public sealed record CodexTurnResult(
    bool Completed,
    string? FinalMessage,
    TokenUsage? Tokens,
    string? Error,
    bool TimedOut,
    bool Cancelled,
    TimeSpan Duration);

/// <summary>
/// Keeps one `codex app-server` process warm (JSON-RPC, one message per line) and runs each execution as an
/// ephemeral thread with a single turn on it. Concurrent executions share the process and are multiplexed by
/// thread id. The process restarts when it dies and quits after <c>idle</c> without any use (zero or less quits
/// right after each use).
/// <para>
/// A run whose <see cref="WorkerSettings.Session"/> is set reuses the thread of the previous run of the same session
/// in the same folder, sandbox and model, so the provider's prompt cache stays warm (for example a subtask and its
/// follow-up on the same worktree). The thread is only reused after a turn that completed, never by two runs at
/// once, and is forgotten by <see cref="ForgetSession"/> or when the process goes away.
/// </para>
/// </summary>
public sealed class CodexAppServerClient(string executable, TimeSpan idle, ILogger? log = null, TimeSpan? handshakeTimeout = null) : IAsyncDisposable
{
    // How long the process may take to start and answer initialize (and the usage read). Tests under load pass more.
    private readonly TimeSpan _handshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SteerSettleTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Most reusable threads kept per process; the least recently used idle one goes first.</summary>
    public const int MaxSessionThreads = 64;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Connection? _conn;
    private int _active;
    private CancellationTokenSource? _idleCts;
    private bool _disposed;
    private long _nextId;

    /// <summary>
    /// Runs one prompt as a turn and waits for it to finish: on a fresh ephemeral thread, or on the idle thread the
    /// same session left in the same folder (see the class summary).
    /// </summary>
    public async Task<CodexTurnResult> RunTurnAsync(
        string cwd,
        string prompt,
        bool readOnly,
        WorkerSettings? settings,
        Func<string, ValueTask> onLine,
        TimeSpan limit,
        CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var state = new TurnState(readOnly, onLine);
        Connection? conn = null;
        string? threadId = null;
        SessionKey? key = string.IsNullOrWhiteSpace(settings?.Session)
            ? null
            : new SessionKey(settings.Session.Trim(), cwd, readOnly, WorkerValues.Clean(settings.Model) ?? "");
        var reusable = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            conn = await AcquireAsync(ct).ConfigureAwait(false);

            using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limited.CancelAfter(limit);
            try
            {
                threadId = key is { } leased ? conn.LeaseSession(leased) : null;
                if (threadId is not null)
                {
                    reusable = true;
                    try
                    {
                        conn.Turns[threadId] = state;
                        await StartTurnAsync(conn, threadId, prompt, settings, state, limited.Token).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException e) when (!conn.Dead)
                    {
                        // The server no longer takes the thread: forget it and run on a fresh one.
                        log?.LogDebug(e, "codex app-server: reused thread refused, starting a new one");
                        conn.Turns.TryRemove(threadId, out _);
                        conn.ReturnSession(key!.Value, threadId, keep: false);
                        reusable = false;
                        threadId = null;
                    }
                }

                if (threadId is null)
                {
                    threadId = await StartThreadAsync(conn, cwd, readOnly, settings, limited.Token).ConfigureAwait(false);
                    reusable = key is { } added && conn.AddSession(added, threadId);
                    conn.Turns[threadId] = state;
                    await StartTurnAsync(conn, threadId, prompt, settings, state, limited.Token).ConfigureAwait(false);
                }

                await WaitTurnAsync(conn, threadId, settings, state, limited.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await InterruptAsync(conn, threadId, state.TurnId).ConfigureAwait(false);
                var cancelled = ct.IsCancellationRequested;
                return new CodexTurnResult(false, Final(state), state.Usage, state.Error, !cancelled, cancelled, clock.Elapsed);
            }

            return new CodexTurnResult(state.Completed, Final(state), state.Usage, state.Error, false, false, clock.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return new CodexTurnResult(false, null, null, null, false, true, clock.Elapsed);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or KeyNotFoundException
                                      or System.ComponentModel.Win32Exception)
        {
            log?.LogWarning(e, "codex app-server turn failed");
            return new CodexTurnResult(false, Final(state), state.Usage, state.Error ?? e.Message, false, false, clock.Elapsed);
        }
        finally
        {
            if (conn is not null)
            {
                if (threadId is not null) conn.Turns.TryRemove(threadId, out _);
                // Only a thread whose turn completed is offered again; anything else may be mid-turn or broken.
                if (reusable && key is { } kept && threadId is not null)
                    conn.ReturnSession(kept, threadId, keep: state.Completed && !conn.Dead);
                await ReleaseAsync(conn).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Waits for the turn to end. A correction sent meanwhile (<see cref="WorkerSettings.Steering"/>) interrupts the
    /// turn (<c>turn/interrupt</c>) and starts a new one on the same thread with the correction (<c>turn/start</c>).
    /// </summary>
    private async Task WaitTurnAsync(
        Connection conn, string threadId, WorkerSettings? settings, TurnState state, CancellationToken ct)
    {
        var steering = settings?.Steering;
        if (steering is null)
        {
            await state.Done.Task.WaitAsync(ct).ConfigureAwait(false);
            return;
        }

        steering.Accept(SteerMethods.TurnInterrupt);
        while (true)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var correction = steering.Corrections.WaitToReadAsync(wait.Token).AsTask();
                var first = await Task.WhenAny(state.Done.Task, correction).ConfigureAwait(false);
                await wait.CancelAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (first == state.Done.Task && steering.TryFinish())
                    return;
            }

            if (!steering.Corrections.TryRead(out var text))
                continue;
            if (!state.Done.Task.IsCompleted)
            {
                await InterruptAsync(conn, threadId, state.TurnId).ConfigureAwait(false);
                try
                {
                    await state.Done.Task.WaitAsync(SteerSettleTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The interrupted turn did not report its end in time; its late end is ignored (see NextTurn).
                }
            }

            log?.LogInformation("codex app-server: turn interrupted by a correction, starting a new turn");
            state.NextTurn();
            await StartTurnAsync(conn, threadId, WorkerSteering.CorrectionTurn(text, state.ReadOnly), settings, state, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Forgets the threads kept for <paramref name="session"/> (its job ended); later runs start fresh ones.</summary>
    public void ForgetSession(string session)
    {
        if (string.IsNullOrWhiteSpace(session))
            return;
        Volatile.Read(ref _conn)?.ForgetSession(session.Trim());
    }

    /// <summary>Number of reusable threads kept for <paramref name="session"/> (diagnostics).</summary>
    public int SessionThreads(string session) => Volatile.Read(ref _conn)?.CountSessions(session) ?? 0;

    private async Task<string> StartThreadAsync(
        Connection conn, string cwd, bool readOnly, WorkerSettings? settings, CancellationToken ct)
    {
        var thread = new JsonObject
        {
            ["cwd"] = cwd,
            ["sandbox"] = readOnly ? "read-only" : "workspace-write",
            ["approvalPolicy"] = "never",
            ["ephemeral"] = true,
        };
        if (!string.IsNullOrWhiteSpace(settings?.Model)) thread["model"] = settings.Model;

        using var reply = ParseReply(await RequestAsync(conn, "thread/start", thread, ct).ConfigureAwait(false), "thread/start");
        return reply.RootElement.GetProperty("result").GetProperty("thread").GetProperty("id").GetString()
            ?? throw new InvalidOperationException("codex thread/start: resposta sem id da thread.");
    }

    private async Task StartTurnAsync(
        Connection conn, string threadId, string prompt, WorkerSettings? settings, TurnState state, CancellationToken ct)
    {
        var turn = new JsonObject
        {
            ["threadId"] = threadId,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt }),
        };
        if (!string.IsNullOrWhiteSpace(settings?.Effort)) turn["effort"] = settings.Effort;
        if (!string.IsNullOrWhiteSpace(settings?.Model)) turn["model"] = settings.Model;

        using var reply = ParseReply(await RequestAsync(conn, "turn/start", turn, ct).ConfigureAwait(false), "turn/start");
        if (reply.RootElement.TryGetProperty("result", out var result)
            && result.TryGetProperty("turn", out var turnEl)
            && turnEl.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String)
            state.TurnId ??= id.GetString();
    }

    /// <summary>
    /// Asks the shared process for the subscription limits (no model call). Returns the raw reply line, the format
    /// <see cref="Budget.CodexUsageReader.Parse"/> reads.
    /// </summary>
    public async Task<string> ReadRateLimitsAsync(CancellationToken ct)
    {
        var conn = await AcquireAsync(ct).ConfigureAwait(false);
        try
        {
            using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limited.CancelAfter(_handshakeTimeout);
            try
            {
                return await RequestAsync(conn, "account/rateLimits/read", null, limited.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException("O codex demorou demais para responder o uso.");
            }
        }
        finally
        {
            await ReleaseAsync(conn).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Connection? conn;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _idleCts?.Cancel();
            conn = _conn;
            _conn = null;
        }
        finally
        {
            _gate.Release();
        }

        if (conn is not null) Die(conn, "codex app-server closed");
    }

    // ---- connection lifecycle -------------------------------------------------------------------------------

    private async Task<Connection> AcquireAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _idleCts?.Cancel();
            var conn = _conn is { Dead: false } alive ? alive : await StartAsync(ct).ConfigureAwait(false);
            _conn = conn;
            _active++;
            return conn;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReleaseAsync(Connection conn)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _active--;
            if (_active > 0 || _disposed || !ReferenceEquals(_conn, conn) || conn.Dead)
                return;
            _idleCts?.Cancel();
            var cts = _idleCts = new CancellationTokenSource();
            _ = ExpireAsync(conn, cts);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ExpireAsync(Connection conn, CancellationTokenSource cts)
    {
        try
        {
            if (idle > TimeSpan.Zero)
                await Task.Delay(idle, cts.Token).ConfigureAwait(false);
            await _gate.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                if (cts.IsCancellationRequested || _active > 0 || !ReferenceEquals(_conn, conn))
                    return;
                _conn = null;
            }
            finally
            {
                _gate.Release();
            }

            Die(conn, "codex app-server idle");
        }
        catch (OperationCanceledException)
        {
            // A new use arrived before the idle time ran out.
        }
        finally
        {
            // The token source is dropped from the field under the gate (every Cancel() happens under it), and only then
            // disposed, so nobody can cancel a disposed source and the token is no longer in use here.
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_idleCts, cts))
                    _idleCts = null;
            }
            finally
            {
                _gate.Release();
            }

            cts.Dispose();
        }
    }

    private async Task<Connection> StartAsync(CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(executable)
            ?? throw new InvalidOperationException($"Executável '{executable}' não encontrado no PATH.");
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        psi.ArgumentList.Add("app-server");
        // One process for every folder: no PWD.
        WorkerEnvironment.Apply(psi, WorkerEnvironment.Overrides(CodexWorker.KeyVariables));

        var process = new Process { StartInfo = psi };
        process.Start();
        // Drained and discarded, so that a full pipe cannot stall the server.
        process.BeginErrorReadLine();
        var conn = new Connection(process);
        _ = Task.Run(() => ReadLoopAsync(conn), CancellationToken.None);

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_handshakeTimeout);
            var init = new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "capataz", ["version"] = "1.0" },
            };
            using (ParseReply(await RequestAsync(conn, "initialize", init, limit.Token).ConfigureAwait(false), "initialize"))
            {
            }

            await SendAsync(conn, """{"method":"initialized"}""", limit.Token).ConfigureAwait(false);
            return conn;
        }
        catch (Exception e)
        {
            Die(conn, "codex app-server handshake failed");
            if (e is OperationCanceledException && !ct.IsCancellationRequested)
                throw new InvalidOperationException("O codex app-server demorou demais para iniciar.");
            throw;
        }
    }

    private void Die(Connection conn, string reason)
    {
        conn.MarkDead();
        ProcessRunner.KillTree(conn.Process);
        foreach (var (id, pending) in conn.Pending)
            if (pending.TrySetException(new InvalidOperationException(reason)))
                conn.Pending.TryRemove(id, out _);
        foreach (var state in conn.Turns.Values)
        {
            state.Error ??= reason;
            state.Done.TrySetResult(true);
        }
    }

    // ---- wire -----------------------------------------------------------------------------------------------

    private async Task<string> RequestAsync(Connection conn, string method, JsonObject? parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Pending[id] = pending;
        try
        {
            if (conn.Dead)
                throw new InvalidOperationException("codex app-server encerrado.");
            var message = new JsonObject { ["id"] = id, ["method"] = method };
            if (parameters is not null) message["params"] = parameters;
            await SendAsync(conn, message.ToJsonString(), ct).ConfigureAwait(false);
            return await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            conn.Pending.TryRemove(id, out _);
        }
    }

    private static async Task SendAsync(Connection conn, string line, CancellationToken ct)
    {
        await conn.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // WaitAsync: writing to a process pipe does not honour cancellation on every platform.
            await conn.Process.StandardInput.WriteAsync(line + "\n").WaitAsync(ct).ConfigureAwait(false);
            await conn.Process.StandardInput.FlushAsync().WaitAsync(ct).ConfigureAwait(false);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException("codex app-server encerrado.", e);
        }
        finally
        {
            conn.WriteLock.Release();
        }
    }

    private async Task InterruptAsync(Connection conn, string? threadId, string? turnId)
    {
        if (threadId is null || turnId is null || conn.Dead)
            return;
        try
        {
            using var limit = new CancellationTokenSource(InterruptTimeout);
            await RequestAsync(conn, "turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId }, limit.Token)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
        {
            // Best effort: the turn may already be over.
        }
    }

    private async Task ReadLoopAsync(Connection conn)
    {
        try
        {
            while (await conn.Process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    await HandleLineAsync(conn, line).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log?.LogDebug(e, "codex app-server: line ignored");
                }
            }
        }
        catch (Exception e)
        {
            log?.LogDebug(e, "codex app-server: read loop ended");
        }
        finally
        {
            Die(conn, "codex app-server encerrou.");
            try
            {
                conn.Process.Dispose();
            }
            catch (InvalidOperationException)
            {
                // Already disposed.
            }
        }
    }

    private async Task HandleLineAsync(Connection conn, string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null;

        if (method is not null && hasId)
        {
            await AnswerServerRequestAsync(conn, root, idEl, method).ConfigureAwait(false);
            return;
        }

        if (hasId)
        {
            if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var id)
                && conn.Pending.TryRemove(id, out var pending))
                pending.TrySetResult(line);
            return;
        }

        if (method is null || !root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return;

        var threadId = ThreadIdOf(method, p);
        if (threadId is null && method.StartsWith("account/", StringComparison.Ordinal))
        {
            // Account-level notices (rate limits) carry no thread: hand them to every active turn.
            foreach (var active in conn.Turns.Values)
            {
                try
                {
                    await active.OnLine(line).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log?.LogDebug(e, "codex app-server: account callback failed");
                }
            }
            return;
        }

        if (threadId is null || !conn.Turns.TryGetValue(threadId, out var state))
            return;

        var finished = state.Apply(method, p);
        try
        {
            await state.OnLine(line).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log?.LogDebug(e, "codex app-server: progress callback failed");
        }

        if (finished)
            state.Done.TrySetResult(true);
    }

    private static string? ThreadIdOf(string method, JsonElement p)
    {
        if (p.TryGetProperty("threadId", out var t) && t.ValueKind == JsonValueKind.String)
            return t.GetString();
        if (method == "thread/started" && p.TryGetProperty("thread", out var thread) && thread.ValueKind == JsonValueKind.Object
            && thread.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString();
        return null;
    }

    /// <summary>Approval requests: accept in workspace-write, decline in read-only. Anything else is refused.</summary>
    private async Task AnswerServerRequestAsync(Connection conn, JsonElement root, JsonElement idEl, string method)
    {
        var readOnly = true;
        if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && ThreadIdOf(method, p) is { } threadId && conn.Turns.TryGetValue(threadId, out var state))
            readOnly = state.ReadOnly;

        var id = idEl.GetRawText();
        string accept = readOnly ? "decline" : "accept";
        if (method.EndsWith("/requestApproval", StringComparison.Ordinal))
        {
            await SendAsync(conn, "{\"id\":" + id + ",\"result\":{\"decision\":\"" + accept + "\"}}", CancellationToken.None)
                .ConfigureAwait(false);
        }
        else if (method is "execCommandApproval" or "applyPatchApproval")
        {
            var legacy = readOnly ? "denied" : "approved";
            await SendAsync(conn, "{\"id\":" + id + ",\"result\":{\"decision\":\"" + legacy + "\"}}", CancellationToken.None)
                .ConfigureAwait(false);
        }
        else
        {
            await SendAsync(conn, "{\"id\":" + id + ",\"error\":{\"code\":-32601,\"message\":\"unsupported\"}}", CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Parses a reply line and throws with the server's message when it carries an error.</summary>
    private static JsonDocument ParseReply(string line, string what)
    {
        var doc = JsonDocument.Parse(line);
        if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            var message = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m)
                ? m.ToString()
                : error.ToString();
            doc.Dispose();
            throw new InvalidOperationException($"codex {what}: {message}");
        }

        return doc;
    }

    private static string? Final(TurnState state) => state.FinalAnswer ?? state.LastMessage;

    // ---- state ----------------------------------------------------------------------------------------------

    /// <summary>What a reused thread must match: the session (job), the folder, the sandbox and the model.</summary>
    private readonly record struct SessionKey(string Session, string Cwd, bool ReadOnly, string Model);

    private sealed class SessionThread(string threadId, long used)
    {
        public string ThreadId { get; } = threadId;
        public bool Busy { get; set; } = true;
        public long Used { get; set; } = used;
    }

    private sealed class Connection(Process process)
    {
        private int _dead;
        private long _clock;
        private readonly Dictionary<SessionKey, SessionThread> _sessions = new();
        private readonly IDisposable _tracked = ActiveProcessRegistry.Track(process.Id, "codex-app-server");

        public Process Process { get; } = process;
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public ConcurrentDictionary<long, TaskCompletionSource<string>> Pending { get; } = new();
        public ConcurrentDictionary<string, TurnState> Turns { get; } = new();
        public bool Dead => Volatile.Read(ref _dead) == 1;

        public void MarkDead()
        {
            Interlocked.Exchange(ref _dead, 1);
            _tracked.Dispose();
        }

        /// <summary>The idle thread kept for the key, now marked busy; null when there is none or it is in use.</summary>
        public string? LeaseSession(SessionKey key)
        {
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(key, out var slot) || slot.Busy)
                    return null;
                slot.Busy = true;
                slot.Used = ++_clock;
                return slot.ThreadId;
            }
        }

        /// <summary>Keeps a fresh thread for the key, busy; false when the key already has one (that one stays).</summary>
        public bool AddSession(SessionKey key, string threadId)
        {
            lock (_sessions)
            {
                if (_sessions.ContainsKey(key))
                    return false;
                if (_sessions.Count >= MaxSessionThreads)
                {
                    var idle = _sessions.Where(e => !e.Value.Busy).OrderBy(e => e.Value.Used).Take(1).ToList();
                    if (idle.Count == 0)
                        return false;
                    _sessions.Remove(idle[0].Key);
                }

                _sessions[key] = new SessionThread(threadId, ++_clock);
                return true;
            }
        }

        /// <summary>Ends a run on a kept thread: idle again when <paramref name="keep"/>, otherwise forgotten.</summary>
        public void ReturnSession(SessionKey key, string threadId, bool keep)
        {
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(key, out var slot) || slot.ThreadId != threadId)
                    return;
                if (keep)
                    slot.Busy = false;
                else
                    _sessions.Remove(key);
            }
        }

        public void ForgetSession(string session)
        {
            lock (_sessions)
            {
                foreach (var key in _sessions.Keys.Where(k => k.Session == session).ToList())
                    _sessions.Remove(key);
            }
        }

        public int CountSessions(string session)
        {
            lock (_sessions)
                return _sessions.Keys.Count(k => k.Session == session);
        }
    }

    private sealed class TurnState(bool readOnly, Func<string, ValueTask> onLine)
    {
        public bool ReadOnly { get; } = readOnly;
        public Func<string, ValueTask> OnLine { get; } = onLine;
        public TaskCompletionSource<bool> Done { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? TurnId { get; set; }
        public TokenUsage? Usage { get; private set; }
        public string? FinalAnswer { get; private set; }
        public string? LastMessage { get; private set; }
        public string? Error { get; set; }
        public bool Completed { get; private set; }

        /// <summary>The turn a correction interrupted: its late notices must not end the next turn.</summary>
        private string? _interruptedTurnId;

        /// <summary>A correction starts another turn on the thread: the per-turn state starts over, the usage adds up.</summary>
        public void NextTurn()
        {
            _interruptedTurnId = TurnId;
            TurnId = null;
            FinalAnswer = null;
            LastMessage = null;
            Error = null;
            Completed = false;
            Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private bool IsInterruptedTurn(JsonElement turn) =>
            _interruptedTurnId is not null && Str(turn, "id") == _interruptedTurnId;

        /// <summary>Folds one notification into the state; true when the turn is over.</summary>
        public bool Apply(string method, JsonElement p)
        {
            switch (method)
            {
                case "turn/started":
                    if (p.TryGetProperty("turn", out var started) && Str(started, "id") is { } turnId && !IsInterruptedTurn(started))
                        TurnId ??= turnId;
                    return false;

                case "item/completed":
                    if (p.TryGetProperty("item", out var item) && Str(item, "type") == "agentMessage" && Str(item, "text") is { } text)
                    {
                        LastMessage = text;
                        if (Str(item, "phase") == "final_answer")
                            FinalAnswer = text;
                    }

                    return false;

                case "thread/tokenUsage/updated":
                    if (p.TryGetProperty("tokenUsage", out var tu) && tu.TryGetProperty("last", out var last)
                        && last.ValueKind == JsonValueKind.Object)
                    {
                        var u = new TokenUsage(
                            Num(last, "inputTokens"),
                            Num(last, "cachedInputTokens"),
                            Num(last, "cacheWriteInputTokens"),
                            Num(last, "outputTokens"),
                            Num(last, "reasoningOutputTokens"));
                        Usage = Usage is null ? u : Usage.Add(u);
                    }

                    return false;

                case "error":
                    if (p.TryGetProperty("willRetry", out var retry) && retry.ValueKind == JsonValueKind.True)
                        return false;
                    Error = p.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object
                        ? Str(err, "message") ?? err.ToString()
                        : Str(p, "message") ?? "error";
                    return false;

                case "turn/completed":
                    if (p.TryGetProperty("turn", out var turn) && turn.ValueKind == JsonValueKind.Object)
                    {
                        if (IsInterruptedTurn(turn))
                            return false;
                        Completed = Str(turn, "status") == "completed";
                        if (!Completed
                            && turn.TryGetProperty("error", out var turnError) && turnError.ValueKind == JsonValueKind.Object)
                            Error = Str(turnError, "message") ?? turnError.ToString();
                        if (!Completed)
                            Error ??= $"turn {Str(turn, "status") ?? "failed"}";
                    }

                    return true;

                default:
                    return false;
            }
        }

        private static string? Str(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        private static long Num(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }
}
