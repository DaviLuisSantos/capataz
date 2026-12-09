using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Universal worker communicating over stdio via the Agent Client Protocol (ACP, JSON-RPC 2.0).
/// Normalizes <c>session/update</c> tool calls into <see cref="WorkerActivityParser"/> lines, enforces
/// worktree boundaries on <c>session/request_permission</c> and serves <c>fs/read_text_file</c> and
/// <c>fs/write_text_file</c> confined to the worktree. With <see cref="AcpWorkerOptions.Pooled"/> the agent process
/// is kept alive between runs by an <see cref="AcpProcessPool"/> (one <c>session/new</c> per run).
/// </summary>
public sealed class AcpWorker(string name, AcpWorkerOptions options, TimeProvider? time = null, AcpProcessPool? pool = null)
    : IWorker, IExecutableWorker
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _poolGate = new();
    private AcpProcessPool? _pool = pool;

    public string Name { get; } = name;
    public string Executable => options.Executable;

    private AcpProcessPool Pool()
    {
        lock (_poolGate)
            return _pool ??= new AcpProcessPool(_time);
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var started = _time.GetTimestamp();
        var realWorkDir = RealPath.Resolve(workingDirectory);
        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"ACP executable '{options.Executable}' was not found on PATH.");

        var effectiveLimit = options.TimeoutSeconds is { } sec && sec > 0
            ? TimeSpan.FromSeconds(sec)
            : timeLimit;
        var readOnly = WorkerPrompts.IsReadOnly(prompt);
        var model = (settings?.Model ?? options.Model) is { } m && !string.IsNullOrWhiteSpace(m) ? m.Trim() : null;
        var pooled = options.Pooled;

        cancellationToken.ThrowIfCancellationRequested();

        using var timeoutCts = new CancellationTokenSource(effectiveLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var state = new RunState();
        var timedOut = false;
        var cancelled = false;
        var healthy = false;
        AcpConnection? connection = null;
        AcpLease? lease = null;

        try
        {
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    state.Reset();
                    try
                    {
                        if (pooled)
                        {
                            lease = await Pool().AcquireAsync(Name, options, linked.Token).ConfigureAwait(false);
                            connection = lease.Connection;
                        }
                        else
                        {
                            connection = AcpConnection.Start(exe, options, realWorkDir);
                        }

                        connection.BeginRun(onProgress);
                        var session = new AcpSession(connection, realWorkDir, readOnly, onProgress, state, linked.Token);
                        await session.ExecuteAsync(prompt, model).ConfigureAwait(false);
                        break;
                    }
                    catch (AcpConnectionLostException) when (lease is { Reused: true } && attempt == 0 && !linked.IsCancellationRequested)
                    {
                        // The parked process died while idle: drop it and run once more on a fresh one.
                        lease!.Invalidate();
                        await lease.DisposeAsync().ConfigureAwait(false);
                        lease = null;
                        connection = null;
                    }
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }

            healthy = state.PromptAnswered && !timedOut && !cancelled;
            if (connection is not null)
            {
                if (!healthy)
                {
                    connection.Kill();
                    await connection.FinishAsync().ConfigureAwait(false);
                }
                else if (!pooled)
                {
                    await connection.CloseGracefullyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
            }

            var elapsed = _time.GetElapsedTime(started);
            var errText = connection?.ErrorTail();
            var exitCode = pooled && healthy ? 0 : connection?.ExitCode ?? -1;
            var msg = state.FinalMessage.ToString().Trim();
            return new WorkerResult(
                exitCode,
                state.Tokens,
                msg.Length == 0 ? null : msg,
                timedOut,
                cancelled,
                elapsed,
                FailureReason: state.DeniedReason,
                ErrorTail: errText);
        }
        finally
        {
            if (lease is not null)
            {
                if (!healthy)
                    lease.Invalidate();
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                connection?.Dispose();
            }
        }
    }

    private sealed class RunState
    {
        public StringBuilder FinalMessage { get; private set; } = new();
        public string? DeniedReason { get; set; }
        public TokenUsage? Tokens { get; set; }

        /// <summary>The agent answered <c>session/prompt</c>, so its process is in a clean state for another session.</summary>
        public bool PromptAnswered { get; set; }

        public void Reset()
        {
            FinalMessage = new StringBuilder();
            DeniedReason = null;
            Tokens = null;
            PromptAnswered = false;
        }
    }

    /// <summary>One run's conversation with the agent: handshake, session, prompt and the agent's requests to us.</summary>
    private sealed class AcpSession(
        AcpConnection connection,
        string realWorkDir,
        bool readOnly,
        Func<OutputLine, ValueTask> onProgress,
        RunState state,
        CancellationToken ct)
    {
        private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
        private string? _sessionId;

        public async Task ExecuteAsync(string prompt, string? model)
        {
            // 1. initialize (once per process)
            if (!connection.Initialized)
            {
                var initId = connection.NextId();
                await connection.SendAsync(new
                {
                    jsonrpc = "2.0",
                    id = initId,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = 1,
                        clientCapabilities = new { fs = new { readTextFile = true, writeTextFile = true } },
                    },
                }, ct).ConfigureAwait(false);
                var initResp = await ReadUntilIdAsync(initId).ConfigureAwait(false)
                    ?? throw new AcpConnectionLostException("ACP agent exited before answering initialize.");
                if (initResp.ValueKind == JsonValueKind.Object && initResp.TryGetProperty("error", out var initErr))
                    throw new InvalidOperationException($"ACP initialize failed: {initErr.GetRawText()}");
                connection.Initialized = true;
            }

            // 2. session/new (once per run)
            var newId = connection.NextId();
            await connection.SendAsync(new
            {
                jsonrpc = "2.0",
                id = newId,
                method = "session/new",
                @params = new { cwd = realWorkDir, mcpServers = Array.Empty<object>() },
            }, ct).ConfigureAwait(false);
            var sessionResp = await ReadUntilIdAsync(newId).ConfigureAwait(false)
                ?? throw new AcpConnectionLostException("ACP agent exited before answering session/new.");
            if (sessionResp is not { ValueKind: JsonValueKind.Object } sr
                || !sr.TryGetProperty("result", out var sres)
                || !sres.TryGetProperty("sessionId", out var sidEl)
                || sidEl.GetString() is not { Length: > 0 } sessionId)
                throw new InvalidOperationException("ACP session/new did not return sessionId.");
            _sessionId = sessionId;

            // 2b. model (best effort: an agent that does not know session/set_model, or the model, just keeps its own)
            if (model is not null && AgentMayAcceptModel(sres, model))
            {
                var modelId = connection.NextId();
                await connection.SendAsync(new
                {
                    jsonrpc = "2.0",
                    id = modelId,
                    method = "session/set_model",
                    @params = new { sessionId, modelId = model },
                }, ct).ConfigureAwait(false);
                if (await ReadUntilIdAsync(modelId).ConfigureAwait(false) is null)
                    throw new AcpConnectionLostException("ACP agent exited before answering session/set_model.");
            }

            // 3. session/prompt
            var promptId = connection.NextId();
            await connection.SendAsync(new
            {
                jsonrpc = "2.0",
                id = promptId,
                method = "session/prompt",
                @params = new
                {
                    sessionId,
                    prompt = new[] { new { type = "text", text = prompt } },
                },
            }, ct).ConfigureAwait(false);
            var promptResp = await ReadUntilIdAsync(promptId).ConfigureAwait(false);
            if (promptResp is { ValueKind: JsonValueKind.Object } pr)
            {
                if (pr.TryGetProperty("result", out var pres))
                {
                    state.PromptAnswered = true;
                    if (pres.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                        state.Tokens = ReadUsage(u);
                    if (state.FinalMessage.Length == 0 && pres.TryGetProperty("text", out var pt) && pt.ValueKind == JsonValueKind.String)
                        state.FinalMessage.Append(pt.GetString());
                }
                else if (pr.TryGetProperty("error", out var perr))
                {
                    state.PromptAnswered = true;
                    state.DeniedReason ??= $"ACP prompt error: {perr.GetRawText()}";
                }
            }
        }

        /// <summary>False only when the agent listed its models in session/new and the requested one is not among them.</summary>
        private static bool AgentMayAcceptModel(JsonElement newSessionResult, string model)
        {
            if (!newSessionResult.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object
                || !models.TryGetProperty("availableModels", out var available) || available.ValueKind != JsonValueKind.Array
                || available.GetArrayLength() == 0)
                return true;
            foreach (var entry in available.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("modelId", out var id)
                    && string.Equals(id.GetString(), model, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static TokenUsage ReadUsage(JsonElement u)
        {
            static long Num(JsonElement e, params string[] names)
            {
                foreach (var n in names)
                    if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l))
                        return l;
                return 0;
            }

            return new TokenUsage(
                Num(u, "inputTokens"),
                Num(u, "cacheReadTokens", "cachedReadTokens"),
                Num(u, "cacheWriteTokens", "cachedWriteTokens"),
                Num(u, "outputTokens"),
                Num(u, "thoughtTokens", "reasoningTokens"));
        }

        private async Task<JsonElement?> ReadUntilIdAsync(int targetId)
        {
            while (true)
            {
                var line = await connection.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    return null;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    // Server-to-client request (has both id and method).
                    if (root.TryGetProperty("id", out var reqId) && root.TryGetProperty("method", out var reqMethod))
                    {
                        root.TryGetProperty("params", out var reqParams);
                        await HandleRequestAsync(
                            JsonSerializer.Deserialize<JsonElement>(reqId.GetRawText()), reqMethod.GetString(), reqParams).ConfigureAwait(false);
                        continue;
                    }

                    // Server notification.
                    if (root.TryGetProperty("method", out var noteMethod))
                    {
                        if (noteMethod.GetString() == "session/update" && root.TryGetProperty("params", out var @params)
                            && !IsOtherSession(@params))
                            await HandleUpdateAsync(@params, state.FinalMessage, onProgress).ConfigureAwait(false);
                        continue;
                    }

                    // JSON-RPC response matching targetId.
                    if (root.TryGetProperty("id", out var respId) && respId.ValueKind == JsonValueKind.Number && respId.TryGetInt32(out var idVal) && idVal == targetId)
                        return root.Clone();
                }
            }
        }

        /// <summary>A pooled agent can still be flushing the previous session's updates; they are not this run's output.</summary>
        private bool IsOtherSession(JsonElement @params) =>
            _sessionId is not null
            && @params.ValueKind == JsonValueKind.Object
            && @params.TryGetProperty("sessionId", out var sid)
            && sid.ValueKind == JsonValueKind.String
            && sid.GetString() != _sessionId;

        private async Task HandleRequestAsync(JsonElement id, string? method, JsonElement @params)
        {
            switch (method)
            {
                case "session/request_permission":
                {
                    var (allow, optionId) = DecidePermission(@params, realWorkDir);
                    if (!allow)
                        state.DeniedReason ??= "ACP worker requested permission outside worktree or unsafe command.";
                    await connection.SendAsync(new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new { outcome = new { outcome = "selected", optionId } },
                    }, ct).ConfigureAwait(false);
                    break;
                }
                case "fs/read_text_file":
                    await HandleReadFileAsync(id, @params).ConfigureAwait(false);
                    break;
                case "fs/write_text_file":
                    await HandleWriteFileAsync(id, @params).ConfigureAwait(false);
                    break;
                default:
                    await SendErrorAsync(id, -32601, $"Unsupported client method '{method}'").ConfigureAwait(false);
                    break;
            }
        }

        private async Task HandleReadFileAsync(JsonElement id, JsonElement @params)
        {
            var path = StringParam(@params, "path");
            var full = ResolvePathInside(path, realWorkDir);
            if (full is null)
            {
                await SendErrorAsync(id, -32602, $"path '{path}' is outside the worktree").ConfigureAwait(false);
                return;
            }

            try
            {
                if (!File.Exists(full))
                {
                    await SendErrorAsync(id, -32002, $"file not found: {path}").ConfigureAwait(false);
                    return;
                }

                var text = await File.ReadAllTextAsync(full, Utf8, ct).ConfigureAwait(false);
                var line = IntParam(@params, "line");
                var limit = IntParam(@params, "limit");
                if (line is not null || limit is not null)
                {
                    var lines = text.Split('\n');
                    var skip = Math.Max((line ?? 1) - 1, 0);
                    var slice = lines.Skip(skip);
                    if (limit is { } take)
                        slice = slice.Take(Math.Max(take, 0));
                    text = string.Join('\n', slice);
                }

                await connection.SendAsync(new { jsonrpc = "2.0", id, result = new { content = text } }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await SendErrorAsync(id, -32603, $"could not read '{path}': {ex.Message}").ConfigureAwait(false);
            }
        }

        private async Task HandleWriteFileAsync(JsonElement id, JsonElement @params)
        {
            var path = StringParam(@params, "path");
            if (readOnly)
            {
                await SendErrorAsync(id, -32000, "write denied: this is a read-only task").ConfigureAwait(false);
                return;
            }

            var full = ResolvePathInside(path, realWorkDir);
            if (full is null)
            {
                await SendErrorAsync(id, -32602, $"path '{path}' is outside the worktree").ConfigureAwait(false);
                return;
            }

            var content = StringParam(@params, "content") ?? "";
            try
            {
                if (Path.GetDirectoryName(full) is { Length: > 0 } parent)
                    Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(full, content, Utf8, ct).ConfigureAwait(false);
                await connection.SendAsync(new { jsonrpc = "2.0", id, result = new { } }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await SendErrorAsync(id, -32603, $"could not write '{path}': {ex.Message}").ConfigureAwait(false);
            }
        }

        private Task SendErrorAsync(JsonElement id, int code, string message) =>
            connection.SendAsync(new { jsonrpc = "2.0", id, error = new { code, message } }, ct);

        private static string? StringParam(JsonElement @params, string key) =>
            @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        private static int? IntParam(JsonElement @params, string key) =>
            @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
                ? i
                : null;
    }

    /// <summary>
    /// Full path of <paramref name="candidate"/> (relative paths resolve against the worktree) when it stays inside
    /// <paramref name="realWorkDir"/>, also after following a symlink or junction; null when it escapes or is empty.
    /// </summary>
    public static string? ResolvePathInside(string? candidate, string realWorkDir)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var workFull = realWorkDir.EndsWith(Path.DirectorySeparatorChar) ? realWorkDir : realWorkDir + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Within(string p) => p.Equals(realWorkDir, cmp) || p.StartsWith(workFull, cmp);

        string full;
        try { full = Path.GetFullPath(Path.IsPathRooted(candidate) ? candidate : Path.Combine(workFull, candidate)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!Within(full))
            return null;

        try
        {
            // Deepest existing directory on the way: a junction or symlink there must not lead out of the worktree.
            var dir = Path.GetDirectoryName(full);
            while (dir is not null && !Directory.Exists(dir))
                dir = Path.GetDirectoryName(dir);
            if (dir is not null)
            {
                var resolved = new DirectoryInfo(dir).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? RealPath.Resolve(dir);
                if (!Within(Path.GetFullPath(resolved)))
                    return null;
            }

            if (File.Exists(full) && new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } target
                && !Within(Path.GetFullPath(target.FullName)))
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return full;
    }

    public static (bool Allow, string OptionId) DecidePermission(JsonElement @params, string realWorkDir)
    {
        var allowed = IsInsideBoundary(@params, realWorkDir);
        string? allowId = null;
        string? rejectId = null;

        if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in opts.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                var id = opt.TryGetProperty("optionId", out var oid) ? oid.GetString() : null;
                var kind = opt.TryGetProperty("kind", out var k) ? k.GetString() : null;
                if (id is null) continue;
                if (allowId is null && (kind?.Contains("allow", StringComparison.OrdinalIgnoreCase) == true
                    || id.Contains("allow", StringComparison.OrdinalIgnoreCase)))
                    allowId = id;
                if (rejectId is null && (kind?.Contains("reject", StringComparison.OrdinalIgnoreCase) == true
                    || id.Contains("reject", StringComparison.OrdinalIgnoreCase)
                    || id.Contains("deny", StringComparison.OrdinalIgnoreCase)))
                    rejectId = id;
            }
        }

        return allowed
            ? (true, allowId ?? "allow_once")
            : (false, rejectId ?? "reject_once");
    }

    public static bool IsInsideBoundary(JsonElement @params, string realWorkDir)
    {
        if (@params.ValueKind != JsonValueKind.Object)
            return true;

        var workFull = realWorkDir.EndsWith(Path.DirectorySeparatorChar) ? realWorkDir : realWorkDir + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        bool CheckPath(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return true;
            var full = Path.GetFullPath(Path.IsPathRooted(candidate) ? candidate : Path.Combine(workFull, candidate));
            return full.Equals(realWorkDir, cmp) || full.StartsWith(workFull, cmp);
        }

        if (@params.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
        {
            if (tc.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
            {
                foreach (var loc in locs.EnumerateArray())
                    if (loc.TryGetProperty("path", out var p) && !CheckPath(p.GetString()))
                        return false;
            }
            if (tc.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in new[] { "path", "file_path", "filePath", "target" })
                    if (raw.TryGetProperty(prop, out var pv) && pv.ValueKind == JsonValueKind.String && !CheckPath(pv.GetString()))
                        return false;
                if (raw.TryGetProperty("command", out var cmd) && cmd.ValueKind == JsonValueKind.String && IsUnsafeCommand(cmd.GetString()))
                    return false;
            }
        }

        return true;
    }

    private static bool IsUnsafeCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var low = command.ToLowerInvariant();
        return low.Contains("rm -rf /") || low.Contains("git push --force") || low.Contains("mkfs.") || low.Contains("format c:");
    }

    private static async Task HandleUpdateAsync(
        JsonElement @params, StringBuilder finalMessage, Func<OutputLine, ValueTask> onProgress)
    {
        if (@params.ValueKind != JsonValueKind.Object)
            return;
        var update = @params.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object ? u : @params;
        var kind = update.TryGetProperty("sessionUpdate", out var su) ? su.GetString() : null;

        if (kind == "agent_message_chunk")
        {
            string? chunk = null;
            if (update.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Object
                && c.TryGetProperty("text", out var ct))
                chunk = ct.GetString();
            else if (update.TryGetProperty("text", out var ut))
                chunk = ut.GetString();
            if (!string.IsNullOrEmpty(chunk))
            {
                finalMessage.Append(chunk);
                // The text of the answer as it is written; AnswerDeltaParser reads this line.
                var chunkJson = JsonSerializer.Serialize(new { type = "agent_message_chunk", text = chunk });
                await onProgress(new OutputLine(OutputStream.StdOut, chunkJson)).ConfigureAwait(false);
            }
        }
        else if (kind is "tool_call" or "tool_call_update")
        {
            var tool = (update.TryGetProperty("title", out var t) ? t.GetString() : null)
                ?? (update.TryGetProperty("kind", out var k) ? k.GetString() : null)
                ?? "tool";
            string? path = null;
            string? cmd = null;
            if (update.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array && locs.GetArrayLength() > 0)
                if (locs[0].TryGetProperty("path", out var lp)) path = lp.GetString();
            if (update.TryGetProperty("rawInput", out var ri) && ri.ValueKind == JsonValueKind.Object)
            {
                path ??= ri.TryGetProperty("file_path", out var fp) ? fp.GetString()
                    : ri.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                cmd = ri.TryGetProperty("command", out var cp) ? cp.GetString() : null;
            }
            var activityJson = JsonSerializer.Serialize(new
            {
                type = "tool_call",
                tool,
                input = new { file_path = path, command = cmd },
            });
            await onProgress(new OutputLine(OutputStream.StdOut, activityJson)).ConfigureAwait(false);
        }
    }
}
