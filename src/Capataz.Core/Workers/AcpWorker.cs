using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// Universal worker communicating over stdio via the Agent Client Protocol (ACP, JSON-RPC 2.0).
/// Normalizes <c>session/update</c> tool calls into <see cref="WorkerActivityParser"/> lines and enforces
/// worktree boundaries on <c>session/request_permission</c>.
/// </summary>
public sealed class AcpWorker(string name, AcpWorkerOptions options, TimeProvider? time = null) : IWorker, IExecutableWorker
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Name { get; } = name;
    public string Executable => options.Executable;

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

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = realWorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        foreach (var arg in options.Arguments)
            psi.ArgumentList.Add(arg);
        foreach (var (k, v) in options.Environment)
            psi.Environment[k] = v;

        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = psi };
        process.Start();

        var errTail = new Queue<string>();
        var stderrPump = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                lock (errTail)
                {
                    errTail.Enqueue(line);
                    while (errTail.Count > 20) errTail.Dequeue();
                }
                await onProgress(new OutputLine(OutputStream.StdErr, line)).ConfigureAwait(false);
            }
        }, CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(effectiveLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var finalMessage = new StringBuilder();
        var deniedReason = (string?)null;
        var timedOut = false;
        var cancelled = false;
        TokenUsage? tokens = null;
        var writeLock = new SemaphoreSlim(1, 1);

        async Task SendJsonAsync(object payload)
        {
            var line = JsonSerializer.Serialize(payload, CapatazJson.Options);
            await writeLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await process.StandardInput.WriteLineAsync(line.AsMemory(), linked.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }

        async Task<JsonElement?> ReadUntilIdAsync(int targetId)
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false);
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
                        var m = reqMethod.GetString();
                        if (m == "session/request_permission")
                        {
                            root.TryGetProperty("params", out var @params);
                            var (allow, optionId) = DecidePermission(@params, realWorkDir);
                            if (!allow)
                                deniedReason ??= "ACP worker requested permission outside worktree or unsafe command.";
                            await SendJsonAsync(new
                            {
                                jsonrpc = "2.0",
                                id = JsonSerializer.Deserialize<JsonElement>(reqId.GetRawText()),
                                result = new { outcome = new { outcome = "selected", optionId } },
                            }).ConfigureAwait(false);
                        }
                        else
                        {
                            await SendJsonAsync(new
                            {
                                jsonrpc = "2.0",
                                id = JsonSerializer.Deserialize<JsonElement>(reqId.GetRawText()),
                                error = new { code = -32601, message = $"Unsupported client method '{m}'" },
                            }).ConfigureAwait(false);
                        }
                        continue;
                    }

                    // Server notification.
                    if (root.TryGetProperty("method", out var noteMethod))
                    {
                        if (noteMethod.GetString() == "session/update" && root.TryGetProperty("params", out var @params))
                            await HandleUpdateAsync(@params, finalMessage, onProgress).ConfigureAwait(false);
                        continue;
                    }

                    // JSON-RPC response matching targetId.
                    if (root.TryGetProperty("id", out var respId) && respId.ValueKind == JsonValueKind.Number && respId.TryGetInt32(out var idVal) && idVal == targetId)
                        return root.Clone();
                }
            }
        }

        try
        {
            // 1. initialize
            await SendJsonAsync(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = 1,
                    clientCapabilities = new { fs = new { readTextFile = true, writeTextFile = true } },
                },
            }).ConfigureAwait(false);
            var initResp = await ReadUntilIdAsync(1).ConfigureAwait(false);
            if (initResp is { ValueKind: JsonValueKind.Object } ir && ir.TryGetProperty("error", out var initErr))
                throw new InvalidOperationException($"ACP initialize failed: {initErr.GetRawText()}");

            // 2. session/new
            await SendJsonAsync(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "session/new",
                @params = new { cwd = realWorkDir, mcpServers = Array.Empty<object>() },
            }).ConfigureAwait(false);
            var sessionResp = await ReadUntilIdAsync(2).ConfigureAwait(false);
            if (sessionResp is not { ValueKind: JsonValueKind.Object } sr
                || !sr.TryGetProperty("result", out var sres)
                || !sres.TryGetProperty("sessionId", out var sidEl)
                || sidEl.GetString() is not { Length: > 0 } sessionId)
                throw new InvalidOperationException("ACP session/new did not return sessionId.");

            // 3. session/prompt
            await SendJsonAsync(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "session/prompt",
                @params = new
                {
                    sessionId,
                    prompt = new[] { new { type = "text", text = prompt } },
                },
            }).ConfigureAwait(false);
            var promptResp = await ReadUntilIdAsync(3).ConfigureAwait(false);
            if (promptResp is { ValueKind: JsonValueKind.Object } pr)
            {
                if (pr.TryGetProperty("result", out var pres))
                {
                    if (pres.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        var input = u.TryGetProperty("inputTokens", out var it) && it.TryGetInt64(out var iv) ? iv : 0;
                        var output = u.TryGetProperty("outputTokens", out var ot) && ot.TryGetInt64(out var ov) ? ov : 0;
                        tokens = new TokenUsage(input, 0, 0, output, 0);
                    }
                    if (finalMessage.Length == 0 && pres.TryGetProperty("text", out var pt) && pt.ValueKind == JsonValueKind.String)
                        finalMessage.Append(pt.GetString());
                }
                else if (pr.TryGetProperty("error", out var perr))
                {
                    deniedReason ??= $"ACP prompt error: {perr.GetRawText()}";
                }
            }

            try { process.StandardInput.Close(); } catch { /* ignore */ }
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); } catch { KillTree(process); }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            KillTree(process);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            KillTree(process);
        }

        try { await stderrPump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* ignore */ }

        var elapsed = _time.GetElapsedTime(started);
        string? errText = null;
        lock (errTail)
        {
            if (errTail.Count > 0) errText = string.Join('\n', errTail);
        }
        var exitCode = process.HasExited ? process.ExitCode : -1;
        var msg = finalMessage.ToString().Trim();
        return new WorkerResult(
            exitCode,
            tokens,
            msg.Length == 0 ? null : msg,
            timedOut,
            cancelled,
            elapsed,
            FailureReason: deniedReason,
            ErrorTail: errText);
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
                finalMessage.Append(chunk);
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

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
    }
}
