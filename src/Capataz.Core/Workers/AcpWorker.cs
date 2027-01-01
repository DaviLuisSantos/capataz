using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Universal worker communicating over stdio via the Agent Client Protocol (ACP, JSON-RPC 2.0).
/// Normalizes <c>session/update</c> tool calls into <see cref="WorkerActivityParser"/> lines, enforces
/// worktree boundaries on <c>session/request_permission</c> and serves <c>fs/read_text_file</c> and
/// <c>fs/write_text_file</c> confined to the worktree. With <see cref="AcpWorkerOptions.Pooled"/> the agent process
/// is kept alive between runs by an <see cref="AcpProcessPool"/> (one <c>session/new</c> per run, except a run that
/// resumes the session an earlier one kept).
/// <c>readableOutside</c> lists the folders and files outside the worktree the agent may read, never write.
/// </summary>
public sealed class AcpWorker(
    string name, AcpWorkerOptions options, TimeProvider? time = null, AcpProcessPool? pool = null,
    IReadOnlyList<string>? readableOutside = null)
    : IWorker, IExecutableWorker, IWorkerDefaults, IResumableWorker
{
    /// <summary>Restriction of the agent process (Sandbox); null or mode off changes nothing.</summary>
    public SandboxOptions? Sandbox { get; init; }

    // A pooled process serves several worktrees, which one sandbox cannot confine.
    private bool Pooled => options.Pooled && !OsSandbox.IsOn(Sandbox);

    /// <summary>A session lives in its process, so only a pooled worker can continue one.</summary>
    public bool CanResume(WorkerSettings? settings) =>
        Pooled && settings is { KeepSession: true, ChatMode: false };

    public void ForgetSession(string sessionId)
    {
        if (Pooled)
            Pool().ForgetSession(Name, sessionId);
    }

    public string? DefaultModel => options.Model;
    // ACP has no standard effort/reasoning parameter (only session/set_model), so WorkerSettings.Effort is ignored here.
    public string? DefaultEffort => null;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _poolGate = new();
    private AcpProcessPool? _pool = pool;

    public string Name { get; } = name;
    public string Executable => options.Executable;

    private AcpProcessPool Pool()
    {
        lock (_poolGate)
            return _pool ??= new AcpProcessPool(time: _time);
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
        var readOnly = WorkerPrompts.IsReadOnly(prompt) || settings?.ChatMode == true;
        var model = (settings?.Model ?? options.Model) is { } m && !string.IsNullOrWhiteSpace(m) ? m.Trim() : null;
        var pooled = Pooled;
        var sandbox = OsSandbox.Policy(Sandbox) is { } policy
            ? policy with { ReadOnly = readOnly, ReadablePaths = readableOutside ?? [], KeepVariables = [.. policy.KeepVariables, .. options.KeepVariables] }
            : null;
        var resume = settings is { KeepSession: true, ChatMode: false } ? WorkerValues.Clean(settings.ResumeSession) : null;
        WorkerResult Unusable() =>
            new(1, null, null, false, false, _time.GetElapsedTime(started), SessionUnusable: true);

        cancellationToken.ThrowIfCancellationRequested();

        using var timeoutCts = new CancellationTokenSource(effectiveLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var state = new RunState();
        var timedOut = false;
        var cancelled = false;
        var healthy = false;
        var keep = false;
        AcpConnection? connection = null;
        AcpLease? lease = null;
        AcpSession? session = null;

        try
        {
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    state.Reset();
                    try
                    {
                        if (resume is not null)
                        {
                            lease = pooled ? Pool().TryAcquireSession(Name, options, resume, realWorkDir) : null;
                            if (lease is null)
                                return Unusable();
                            connection = lease.Connection;
                        }
                        else if (pooled)
                        {
                            lease = await Pool().AcquireAsync(Name, options, linked.Token).ConfigureAwait(false);
                            connection = lease.Connection;
                        }
                        else
                        {
                            connection = AcpConnection.Start(exe, options, realWorkDir, sandbox: sandbox);
                        }

                        connection.BeginRun(onProgress);
                        if (connection.SandboxWarning is { } warning)
                            await onProgress(new OutputLine(OutputStream.StdErr, warning)).ConfigureAwait(false);
                        session = new AcpSession(
                            connection, realWorkDir, readOnly, onProgress, state, linked.Token, settings?.Steering,
                            settings?.McpServers, readableOutside, settings?.Images,
                            TimeSpan.FromSeconds(Math.Max(0, options.SilenceTimeoutSeconds)));
                        await session.ExecuteAsync(prompt, model, resume).ConfigureAwait(false);
                        break;
                    }
                    catch (AcpConnectionLostException) when (resume is not null && !linked.IsCancellationRequested)
                    {
                        // The session died with its process: the caller starts over with the whole request.
                        lease!.Invalidate();
                        return Unusable();
                    }
                    catch (AcpSilentException e)
                    {
                        // Whether it hung or keeps retrying a refused call, waiting for the whole time limit brings nothing.
                        if (attempt > 0 || resume is not null || state.Started || linked.IsCancellationRequested)
                        {
                            state.PromptError ??= e.Message;
                            break;
                        }
                        connection!.Kill();
                        await connection.FinishAsync().ConfigureAwait(false);
                        lease?.Invalidate();
                        if (lease is not null)
                            await lease.DisposeAsync().ConfigureAwait(false);
                        else
                            connection.Dispose();
                        lease = null;
                        connection = null;
                        session = null;
                    }
                    catch (AcpConnectionLostException) when (lease is { Reused: true } && attempt == 0 && !linked.IsCancellationRequested)
                    {
                        // The parked process died while idle: drop it and run once more on a fresh one.
                        lease!.Invalidate();
                        await lease.DisposeAsync().ConfigureAwait(false);
                        lease = null;
                        connection = null;
                        session = null;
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
            keep = healthy;
            // Interrupted mid-prompt: ask the agent to stop (session/cancel). When it answers the prompt within the
            // grace the process is in a clean state and stays usable; otherwise it is killed as before.
            if ((timedOut || cancelled) && session is not null && connection is { IsAlive: true }
                && ProcessRunner.InterruptGrace is var grace && grace > TimeSpan.Zero)
                keep = await session.CancelAsync(grace).ConfigureAwait(false);

            if (connection is not null)
            {
                if (!keep)
                {
                    connection.Kill();
                    await connection.FinishAsync().ConfigureAwait(false);
                }
                else if (!pooled)
                {
                    await connection.CloseGracefullyAsync(TimeSpan.FromSeconds(Math.Max(1, options.CloseGraceSeconds))).ConfigureAwait(false);
                }
            }

            var elapsed = _time.GetElapsedTime(started);
            var errText = connection?.ErrorTail();
            var exitCode = pooled && healthy ? 0
                : keep && !healthy ? -1 // interrupted run whose agent stopped cleanly after session/cancel
                : connection?.ExitCode ?? -1;
            var msg = state.FinalMessage.ToString().Trim();
            string? keptSession = null;
            if (healthy && lease is not null && settings is { KeepSession: true, ChatMode: false }
                && session?.SessionId is { } id)
            {
                Pool().KeepSession(Name, id, realWorkDir, lease.Connection);
                keptSession = id;
            }
            return WithQuotaFailure(new WorkerResult(
                exitCode,
                state.Tokens,
                msg.Length == 0 ? null : msg,
                timedOut,
                cancelled,
                elapsed,
                FailureReason: state.FailureReason(msg.Length > 0),
                ErrorTail: errText,
                SessionId: keptSession));
        }
        finally
        {
            if (lease is not null)
            {
                if (!keep)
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

        /// <summary>Tool calls whose end was already reported, so a repeated final update emits nothing.</summary>
        public HashSet<string> EndedCalls { get; } = new(StringComparer.Ordinal);

        /// <summary>Why the prompt itself failed (an error answer to <c>session/prompt</c>).</summary>
        public string? PromptError { get; set; }

        /// <summary>The first permission request this run refused, with the tool and path it was for.</summary>
        public string? DeniedReason { get; set; }

        /// <summary>An edit the agent asked for during a read-only task: it misread the task, whatever it answers.</summary>
        public string? ReadOnlyEditDenied { get; set; }

        /// <summary>
        /// A refused permission (a path outside the worktree, an unsafe command) fails the run only when the agent then
        /// delivered nothing: the refused action did not happen, and an agent that went on and finished the prompt
        /// with an answer has a result to judge. An edit asked for during a read-only task always fails it.
        /// </summary>
        public string? FailureReason(bool answered) =>
            PromptError ?? ReadOnlyEditDenied ?? (PromptAnswered && answered ? null : DeniedReason);
        public TokenUsage? Tokens { get; set; }

        /// <summary>The agent already wrote or did something.</summary>
        public bool Started => FinalMessage.Length > 0 || EndedCalls.Count > 0;

        /// <summary>The agent answered <c>session/prompt</c>, so its process is in a clean state for another session.</summary>
        public bool PromptAnswered { get; set; }

        public void Reset()
        {
            FinalMessage = new StringBuilder();
            EndedCalls.Clear();
            DeniedReason = null;
            ReadOnlyEditDenied = null;
            PromptError = null;
            Tokens = null;
            PromptAnswered = false;
        }

        /// <summary>A correction starts another prompt in the session: its answer starts over, the usage adds up.</summary>
        public void NextPrompt()
        {
            FinalMessage = new StringBuilder();
            PromptAnswered = false;
        }

        public void AddTokens(TokenUsage usage) => Tokens = Tokens is null ? usage : Tokens.Add(usage);
    }

    /// <summary>One run's conversation with the agent: handshake, session, prompt and the agent's requests to us.</summary>
    private sealed class AcpSession(
        AcpConnection connection,
        string realWorkDir,
        bool readOnly,
        Func<OutputLine, ValueTask> onProgress,
        RunState state,
        CancellationToken ct,
        WorkerSteering? steering = null,
        IReadOnlyList<ResolvedMcpServer>? mcpServers = null,
        IReadOnlyList<string>? readableOutside = null,
        IReadOnlyList<PromptImage>? images = null,
        TimeSpan silence = default)
    {
        /// <summary>What <see cref="ReadUntilIdAsync"/> returns when a correction arrived before the awaited answer.</summary>
        private static readonly JsonElement Steered = JsonDocument.Parse("\"steered\"").RootElement.Clone();

        private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
        private string? _sessionId;
        private int? _promptId;
        private bool _cancelling;

        /// <summary>The run's token; <see cref="CancelAsync"/> swaps it for the grace window.</summary>
        private CancellationToken _ct = ct;

        /// <summary>The ACP session of this run, once <c>session/new</c> answered.</summary>
        public string? SessionId => _sessionId;

        /// <summary>
        /// Sends <c>session/cancel</c> for the prompt in flight and waits up to <paramref name="grace"/> for the agent
        /// to answer it (stopReason <c>cancelled</c>), still serving its requests meanwhile. True when it answered: the
        /// process is then in a clean state. False when there was no prompt in flight, the input was left with a
        /// partial line, the agent died or the grace ran out.
        /// </summary>
        public async Task<bool> CancelAsync(TimeSpan grace)
        {
            if (state.PromptAnswered)
                return true;
            if (SessionId is not { } sessionId || _promptId is not { } promptId || connection.WriteTorn)
                return false;

            using var graceCts = new CancellationTokenSource(grace);
            _ct = graceCts.Token;
            _cancelling = true;
            try
            {
                // A notification (no id): the answer that matters is the one to the pending session/prompt.
                await connection.SendAsync(new
                {
                    jsonrpc = "2.0",
                    method = "session/cancel",
                    @params = new { sessionId },
                }, CancellationToken.None).WaitAsync(graceCts.Token).ConfigureAwait(false);

                if (await ReadUntilIdAsync(promptId).ConfigureAwait(false) is not { ValueKind: JsonValueKind.Object } resp)
                    return false;
                if (resp.TryGetProperty("result", out var res))
                {
                    state.PromptAnswered = true;
                    if (res.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                        state.Tokens = ReadUsage(u);
                }
                else if (resp.TryGetProperty("error", out _))
                {
                    state.PromptAnswered = true;
                }
                return state.PromptAnswered;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                // AcpConnectionLostException and ObjectDisposedException included.
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <param name="resume">A session this process already holds: only the prompt is sent to it.</param>
        public async Task ExecuteAsync(string prompt, string? model, string? resume = null)
        {
            if (resume is not null)
            {
                _sessionId = resume;
                await ConverseAsync(resume, prompt).ConfigureAwait(false);
                return;
            }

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
                }, _ct).ConfigureAwait(false);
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
                @params = new { cwd = realWorkDir, mcpServers = BuildAcpMcpServers(mcpServers) },
            }, _ct).ConfigureAwait(false);
            var sessionResp = await ReadUntilIdAsync(newId).ConfigureAwait(false)
                ?? throw new AcpConnectionLostException("ACP agent exited before answering session/new.");
            // A refused session (not signed in, no plan) says why; the failure classifier reads that text.
            if (sessionResp.ValueKind == JsonValueKind.Object && sessionResp.TryGetProperty("error", out var newErr))
                throw new InvalidOperationException($"ACP session/new failed: {newErr.GetRawText()}");
            if (sessionResp is not { ValueKind: JsonValueKind.Object } sr
                || !sr.TryGetProperty("result", out var sres)
                || !sres.TryGetProperty("sessionId", out var sidEl)
                || sidEl.GetString() is not { Length: > 0 } sessionId)
            throw new InvalidOperationException("ACP session/new did not return sessionId.");
            _sessionId = sessionId;

            static object[] BuildAcpMcpServers(IReadOnlyList<ResolvedMcpServer>? servers)
            {
                if (servers is not { Count: > 0 })
                    return Array.Empty<object>();
                var result = new List<object>();
                foreach (var server in servers)
                {
                    var type = string.IsNullOrWhiteSpace(server.Type) ? "http" : server.Type.Trim();
                    if (type.Equals("stdio", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(new
                        {
                            name = server.Name,
                            command = server.Command ?? "",
                            args = server.Args ?? (IReadOnlyList<string>)Array.Empty<string>(),
                            env = server.Env is { Count: > 0 }
                                ? server.Env.Select(kv => new { name = kv.Key, value = kv.Value }).ToArray()
                                : Array.Empty<object>(),
                        });
                    }
                    else
                    {
                        result.Add(new
                        {
                            type,
                            name = server.Name,
                            url = server.Url ?? "",
                            headers = server.Headers is { Count: > 0 }
                                ? server.Headers.Select(kv => new { name = kv.Key, value = kv.Value }).ToArray()
                                : Array.Empty<object>(),
                        });
                    }
                }
                return result.ToArray();
            }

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
                }, _ct).ConfigureAwait(false);
                if (await ReadUntilIdAsync(modelId).ConfigureAwait(false) is null)
                    throw new AcpConnectionLostException("ACP agent exited before answering session/set_model.");
            }

            await ConverseAsync(sessionId, prompt).ConfigureAwait(false);
        }

        private const int MaxNudges = 2;

        private const string GoOnTurn =
            "Your last turn reached the output limit while thinking, and no answer came out. Go on from where you were, with little "
            + "thinking: do not go over it again. If only the answer is missing, write it now, complete and in the format asked for.";

        /// <summary>Whether the prompt ended with thinking alone, as a model does when it spends its whole output limit on it.</summary>
        private static bool EndedThinking(JsonElement? promptResp) =>
            promptResp is { ValueKind: JsonValueKind.Object } answer
            && answer.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
            && ReadUsage(usage) is { OutputTokens: 0, ReasoningOutputTokens: > 0 };

        // 3. session/prompt; a correction sent meanwhile cancels it (session/cancel) and is sent as the next prompt
        // in the same session.
        private async Task ConverseAsync(string sessionId, string prompt)
        {
            var promptId = await SendPromptAsync(sessionId, prompt, images).ConfigureAwait(false);
            steering?.Accept(SteerMethods.SessionCancel);
            var nudges = 0;
            while (true)
            {
                var promptResp = await ReadUntilIdAsync(promptId, steering).ConfigureAwait(false);
                if (promptResp is { ValueKind: JsonValueKind.String })
                {
                    await CancelForCorrectionAsync(sessionId, promptId).ConfigureAwait(false);
                }
                else
                {
                    ReadPromptAnswer(promptResp);
                    // The thinking stays in the session, so going on costs less than the same prompt from the start.
                    if (EndedThinking(promptResp) && nudges++ < MaxNudges)
                    {
                        state.NextPrompt();
                        promptId = await SendPromptAsync(sessionId, GoOnTurn).ConfigureAwait(false);
                        continue;
                    }
                    if (steering is null || promptResp is null || steering.TryFinish())
                        return;
                }

                if (!steering!.Corrections.TryRead(out var correction))
                    continue;
                state.NextPrompt();
                promptId = await SendPromptAsync(sessionId, WorkerSteering.CorrectionTurn(correction, readOnly)).ConfigureAwait(false);
            }
        }

        private async Task<int> SendPromptAsync(string sessionId, string text, IReadOnlyList<PromptImage>? attached = null)
        {
            var content = new List<object> { new { type = "text", text } };
            foreach (var image in attached ?? [])
            {
                var data = Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, _ct).ConfigureAwait(false));
                content.Add(new { type = "image", mimeType = image.Mime, data });
            }
            var promptId = connection.NextId();
            await connection.SendAsync(new
            {
                jsonrpc = "2.0",
                id = promptId,
                method = "session/prompt",
                @params = new
                {
                    sessionId,
                    prompt = content,
                },
            }, _ct).ConfigureAwait(false);
            _promptId = promptId;
            return promptId;
        }

        private void ReadPromptAnswer(JsonElement? promptResp)
        {
            if (promptResp is not { ValueKind: JsonValueKind.Object } pr)
                return;
            if (pr.TryGetProperty("result", out var pres))
            {
                state.PromptAnswered = true;
                if (pres.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    state.AddTokens(ReadUsage(u));
                if (state.FinalMessage.Length == 0 && pres.TryGetProperty("text", out var pt) && pt.ValueKind == JsonValueKind.String)
                    state.FinalMessage.Append(pt.GetString());
            }
            else if (pr.TryGetProperty("error", out var perr))
            {
                state.PromptAnswered = true;
                state.PromptError ??= $"ACP prompt error: {perr.GetRawText()}";
            }
        }

        /// <summary>
        /// Stops the prompt in flight for a correction: <c>session/cancel</c>, then waits for the agent to answer the
        /// prompt (stopReason <c>cancelled</c>), refusing its requests for the cancelled turn meanwhile.
        /// </summary>
        private async Task CancelForCorrectionAsync(string sessionId, int promptId)
        {
            _cancelling = true;
            try
            {
                await connection.SendAsync(new
                {
                    jsonrpc = "2.0",
                    method = "session/cancel",
                    @params = new { sessionId },
                }, _ct).ConfigureAwait(false);
                var resp = await ReadUntilIdAsync(promptId).ConfigureAwait(false)
                    ?? throw new AcpConnectionLostException("ACP agent exited before answering the cancelled prompt.");
                if (resp.ValueKind == JsonValueKind.Object && resp.TryGetProperty("result", out var res)
                    && res.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    state.AddTokens(ReadUsage(u));
            }
            finally
            {
                _cancelling = false;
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

        private async Task<string?> ReadLineAsync(CancellationToken token)
        {
            if (silence <= TimeSpan.Zero)
                return await connection.ReadLineAsync(token).ConfigureAwait(false);
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(token);
            quiet.CancelAfter(silence);
            try
            {
                return await connection.ReadLineAsync(quiet.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new AcpSilentException($"ACP agent sent nothing for {(int)silence.TotalSeconds} s.");
            }
        }

        /// <summary>The next line from the agent, or (true, null) when a correction arrived first. A line is never lost.</summary>
        private async Task<(bool Steered, string? Line)> ReadLineOrCorrectionAsync(WorkerSteering corrections)
        {
            if (corrections.Corrections.TryPeek(out _))
                return (true, null);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var read = ReadLineAsync(wait.Token);
            var correction = corrections.Corrections.WaitToReadAsync(wait.Token).AsTask();
            var first = await Task.WhenAny(read, correction).ConfigureAwait(false);
            await wait.CancelAsync().ConfigureAwait(false);
            if (first == read)
                return (false, await read.ConfigureAwait(false));
            try
            {
                // The line may have arrived meanwhile; a cancelled read keeps it for the next call.
                return (false, await read.ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
            {
                return (true, null);
            }
        }

        /// <summary>
        /// Reads until the answer to <paramref name="targetId"/>, serving the agent's requests meanwhile. With
        /// <paramref name="corrections"/>, returns <see cref="Steered"/> as soon as a correction waits.
        /// </summary>
        private async Task<JsonElement?> ReadUntilIdAsync(int targetId, WorkerSteering? corrections = null)
        {
            while (true)
            {
                string? line;
                if (corrections is null)
                    line = await ReadLineAsync(_ct).ConfigureAwait(false);
                else
                {
                    var (steered, read) = await ReadLineOrCorrectionAsync(corrections).ConfigureAwait(false);
                    if (steered)
                        return Steered;
                    line = read;
                }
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
                            await HandleUpdateAsync(@params, state.FinalMessage, state.EndedCalls, onProgress).ConfigureAwait(false);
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
            // After session/cancel the client answers pending permission requests with "cancelled" (ACP spec) and
            // does no more work for the turn.
            if (_cancelling)
            {
                if (method == "session/request_permission")
                    await connection.SendAsync(new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new { outcome = new { outcome = "cancelled" } },
                    }, _ct).ConfigureAwait(false);
                else
                    await SendErrorAsync(id, -32800, "the prompt turn was cancelled").ConfigureAwait(false);
                return;
            }

            switch (method)
            {
                case "session/request_permission":
                {
                    var (allow, optionId) = DecidePermission(@params, realWorkDir, readOnly, readableOutside);
                    if (!allow)
                    {
                        var denied = DescribeDenial(@params, readOnly);
                        state.DeniedReason ??= denied;
                        if (readOnly && IsEditRequest(@params))
                            state.ReadOnlyEditDenied ??= denied;
                        // Logged even when the run goes on to deliver: the log says what was refused.
                        await onProgress(new OutputLine(OutputStream.StdErr, $"[capataz] permission refused: {denied}")).ConfigureAwait(false);
                    }
                    await connection.SendAsync(new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new { outcome = new { outcome = "selected", optionId } },
                    }, _ct).ConfigureAwait(false);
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
            var full = ResolvePathInside(path, realWorkDir) ?? ResolveReadable(path, readableOutside ?? []);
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

                // The server keeps its logs and database open for writing, so the read has to share with that writer.
                await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Utf8);
                var text = await reader.ReadToEndAsync(_ct).ConfigureAwait(false);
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

                await connection.SendAsync(new { jsonrpc = "2.0", id, result = new { content = text } }, _ct).ConfigureAwait(false);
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
                await File.WriteAllTextAsync(full, content, Utf8, _ct).ConfigureAwait(false);
                await connection.SendAsync(new { jsonrpc = "2.0", id, result = new { } }, _ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await SendErrorAsync(id, -32603, $"could not write '{path}': {ex.Message}").ConfigureAwait(false);
            }
        }

        private Task SendErrorAsync(JsonElement id, int code, string message) =>
            connection.SendAsync(new { jsonrpc = "2.0", id, error = new { code, message } }, _ct);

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

    private static readonly string[] QuotaMessageCues =
    [
        "quota reached", "quota exceeded", "usage limit", "hit your limit", "upgrade your subscription",
    ];

    /// <summary>
    /// Converts a short provider quota/auth error returned as a normal ACP message (<c>exitCode: 0</c>) into a failure
    /// so the scheduler opens the circuit breaker and fails over to another worker.
    /// </summary>
    public static WorkerResult WithQuotaFailure(WorkerResult result)
    {
        if (result.FailureReason is not null || result.TimedOut || result.Cancelled || string.IsNullOrWhiteSpace(result.FinalMessage))
            return result;

        var msg = result.FinalMessage.Trim();
        if (msg.Length > 600 || msg.Contains("```", StringComparison.Ordinal))
            return result;

        var looksLikeNotice = msg.StartsWith('⚠')
            || QuotaMessageCues.Any(c => msg.Contains(c, StringComparison.OrdinalIgnoreCase));
        if (!looksLikeNotice)
            return result;

        var classified = FailureClassifier.Classify(msg);
        if (classified.Class is not (FailureClass.QuotaExhausted or FailureClass.RateLimited or FailureClass.ProviderAuthOrBilling))
            return result;

        var singleLine = string.Join(' ', msg.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return result with
        {
            FailureReason = singleLine,
            ExitCode = result.ExitCode == 0 ? 1 : result.ExitCode,
        };
    }

    private static string NormalizeCandidatePath(string candidate)
    {
        var t = candidate.Trim();
        if (OperatingSystem.IsWindows() && t.Length >= 3 && t[0] == '/' && char.IsLetter(t[1]) && t[2] == ':')
            return t[1..];
        return t;
    }

    /// <summary>
    /// Full path of <paramref name="candidate"/> (relative paths resolve against the worktree) when it stays inside
    /// <paramref name="realWorkDir"/>, also after following a symlink or junction; null when it escapes or is empty.
    /// </summary>
    public static string? ResolvePathInside(string? candidate, string realWorkDir)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;
        candidate = NormalizeCandidatePath(candidate);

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

    /// <summary>The reason of a refused permission request, naming the tool and the path or command it was for.</summary>
    public static string DescribeDenial(JsonElement @params, bool readOnly)
    {
        var why = readOnly && IsEditRequest(@params)
            ? "ACP worker asked to change a file during a read-only task"
            : "ACP worker requested permission outside worktree or unsafe command";
        string? tool = null, target = null;
        if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("toolCall", out var call)
            && call.ValueKind == JsonValueKind.Object)
        {
            tool = Text(call, "title") ?? Text(call, "kind");
            if (call.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
                foreach (var loc in locs.EnumerateArray())
                    if ((target = Text(loc, "path")) is not null)
                        break;
            if (target is null && call.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object)
                target = Text(raw, "file_path") ?? Text(raw, "path") ?? Text(raw, "command");
        }
        var what = (tool, target) switch
        {
            (null, null) => null,
            (not null, null) => tool,
            (null, not null) => target,
            _ => $"{tool} {target}",
        };
        if (what is { Length: > 200 })
            what = what[..200] + "...";
        return what is null ? why + "." : $"{why}: {what}";

        static string? Text(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } t ? t : null;
    }

    /// <param name="readOnly">A read-only task: requests to edit, delete or move files are rejected as well.</param>
    /// <param name="readableOutside">Folders and files outside the worktree that reads and searches may reach.</param>
    public static (bool Allow, string OptionId) DecidePermission(
        JsonElement @params, string realWorkDir, bool readOnly = false, IReadOnlyList<string>? readableOutside = null)
    {
        var allowed = (IsInsideBoundary(@params, realWorkDir) || IsAllowedRead(@params, realWorkDir, readableOutside))
            && !(readOnly && IsEditRequest(@params));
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

    /// <summary>The tool call asks to change files (ACP tool kinds <c>edit</c>, <c>delete</c> and <c>move</c>).</summary>
    public static bool IsEditRequest(JsonElement @params) =>
        @params.ValueKind == JsonValueKind.Object
        && @params.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object
        && tc.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
        && k.GetString() is "edit" or "delete" or "move";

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
            var normalized = NormalizeCandidatePath(candidate);
            var full = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized : Path.Combine(workFull, normalized));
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

    /// <summary>The paths a tool call names, in its <c>locations</c> and its <c>rawInput</c>.</summary>
    private static IEnumerable<string> RequestPaths(JsonElement toolCall)
    {
        if (toolCall.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
        {
            foreach (var loc in locs.EnumerateArray())
                if (loc.ValueKind == JsonValueKind.Object && loc.TryGetProperty("path", out var p)
                    && p.ValueKind == JsonValueKind.String && p.GetString() is { } path && !string.IsNullOrWhiteSpace(path))
                    yield return path;
        }

        if (toolCall.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in new[] { "path", "file_path", "filePath", "target" })
                if (raw.TryGetProperty(prop, out var pv) && pv.ValueKind == JsonValueKind.String
                    && pv.GetString() is { } path && !string.IsNullOrWhiteSpace(path))
                    yield return path;
        }
    }

    /// <summary>
    /// A read or search, with no command, whose paths are all absolute and in the worktree or in
    /// <paramref name="readableOutside"/>.
    /// </summary>
    private static bool IsAllowedRead(JsonElement @params, string realWorkDir, IReadOnlyList<string>? readableOutside)
    {
        if (readableOutside is not { Count: > 0 }
            || @params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("toolCall", out var tc) || tc.ValueKind != JsonValueKind.Object
            || !tc.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
            || kind.GetString() is not ("read" or "search"))
            return false;

        // A command (or an input of unknown shape) can do anything with the paths it names.
        if (tc.TryGetProperty("rawInput", out var raw) && raw.ValueKind != JsonValueKind.Null
            && (raw.ValueKind != JsonValueKind.Object || raw.TryGetProperty("command", out _)))
            return false;

        string[] roots = [realWorkDir, .. readableOutside];
        return RequestPaths(tc).All(p => ResolveReadable(p, roots) is not null);
    }

    /// <summary>
    /// Full path of <paramref name="candidate"/> when it is absolute and names one of the <paramref name="entries"/>, or
    /// something inside one that is a folder, also after resolving <c>..</c> and links; otherwise null.
    /// </summary>
    private static string? ResolveReadable(string? candidate, IReadOnlyList<string> entries)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;
        var normalized = NormalizeCandidatePath(candidate);
        if (!Path.IsPathFullyQualified(normalized))
            return null;

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var entry in entries)
        {
            var isEntry = full.Equals(Path.TrimEndingDirectorySeparator(entry), cmp);
            if (Directory.Exists(entry))
            {
                if (isEntry)
                    return full;
                if (ResolvePathInside(full, entry) is { } inside)
                    return inside;
            }
            // A single file: the path must name it, and it must not be a link to something else.
            else if (isEntry && Path.GetDirectoryName(full) is { } parent && ResolvePathInside(full, parent) is not null
                && new FileInfo(full).LinkTarget is null)
            {
                return full;
            }
        }

        return null;
    }

    private static bool IsUnsafeCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var low = command.ToLowerInvariant();
        return low.Contains("rm -rf /") || low.Contains("git push --force") || low.Contains("mkfs.") || low.Contains("format c:");
    }

    private static async Task HandleUpdateAsync(
        JsonElement @params, StringBuilder finalMessage, HashSet<string> endedCalls, Func<OutputLine, ValueTask> onProgress)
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
        else if (kind == "tool_call_update")
        {
            await EmitToolCallEndAsync(update, endedCalls, onProgress).ConfigureAwait(false);
        }
        else if (kind == "tool_call")
        {
            var acpKind = update.TryGetProperty("kind", out var k) ? k.GetString() : null;
            var tool = (update.TryGetProperty("title", out var t) ? t.GetString() : null)
                ?? acpKind
                ?? "tool";
            string? path = null;
            string? cmd = null;
            int? locLine = null;
            string? rawDigest = null;
            if (update.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array && locs.GetArrayLength() > 0)
            {
                if (locs[0].TryGetProperty("path", out var lp)) path = lp.GetString();
                if (locs[0].TryGetProperty("line", out var ll) && ll.ValueKind == JsonValueKind.Number && ll.TryGetInt32(out var lineVal))
                    locLine = lineVal;
            }
            if (update.TryGetProperty("rawInput", out var ri) && ri.ValueKind == JsonValueKind.Object)
            {
                path ??= ri.TryGetProperty("file_path", out var fp) ? fp.GetString()
                    : ri.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                cmd = ri.TryGetProperty("command", out var cp) ? cp.GetString() : null;
                rawDigest = WorkerActivityParser.Fingerprint(ri);
            }
            var activityJson = JsonSerializer.Serialize(new
            {
                type = "tool_call",
                callId = ToolCallId(update),
                tool,
                kind = acpKind,
                input = new { file_path = path, command = cmd, line = locLine, digest = rawDigest },
            });
            await onProgress(new OutputLine(OutputStream.StdOut, activityJson)).ConfigureAwait(false);
            // Some agents announce a call that is already over.
            await EmitToolCallEndAsync(update, endedCalls, onProgress).ConfigureAwait(false);
        }
    }

    private static string? ToolCallId(JsonElement update) =>
        update.TryGetProperty("toolCallId", out var id) && id.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(id.GetString())
            ? id.GetString()
            : null;

    /// <summary>
    /// The end of a tool call as a synthetic <c>tool_call_update</c> line (not <c>tool_result</c>, which would feed the
    /// trajectory tracker), once per call: ACP agents send several updates per call, and only the final status counts.
    /// </summary>
    private static async Task EmitToolCallEndAsync(
        JsonElement update, HashSet<string> endedCalls, Func<OutputLine, ValueTask> onProgress)
    {
        var status = update.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
        if (status is not ("completed" or "failed"))
            return;
        var callId = ToolCallId(update);
        if (callId is null || !endedCalls.Add(callId))
            return;

        int? exitCode = null;
        string? error = null;
        if (update.TryGetProperty("rawOutput", out var ro))
        {
            if (ro.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "exit_code", "exitCode" })
                    if (ro.TryGetProperty(name, out var ec) && ec.ValueKind == JsonValueKind.Number && ec.TryGetInt32(out var code))
                    {
                        exitCode = code;
                        break;
                    }
                foreach (var name in new[] { "error", "stderr", "message" })
                    if (ro.TryGetProperty(name, out var em) && em.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(em.GetString()))
                    {
                        error = em.GetString();
                        break;
                    }
            }
            else if (ro.ValueKind == JsonValueKind.String && status == "failed")
                error = ro.GetString();
        }
        if (status == "failed")
            error = FirstLineOf(error, 160) ?? FirstLineOf(ContentText(update), 160);
        else
            error = null;

        var json = JsonSerializer.Serialize(new { type = "tool_call_update", callId, status, exitCode, error });
        await onProgress(new OutputLine(OutputStream.StdOut, json)).ConfigureAwait(false);
    }

    private static string? ContentText(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.Object
                && inner.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                return t.GetString();
        }
        return null;
    }

    private static string? FirstLineOf(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        return line.Length <= max ? line : line[..max];
    }
}
