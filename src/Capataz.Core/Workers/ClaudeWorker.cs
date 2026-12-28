using System.Globalization;
using System.Text.Json;
using Capataz.Core.Approvals;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>Facts extracted from the result line of `claude -p --output-format stream-json` (or the single JSON of `json`).</summary>
public sealed record ClaudeWorkerOutput(
    bool IsError,
    string? Message,
    TokenUsage? Tokens,
    decimal? CostUsd,
    bool BudgetHit = false,
    string? SessionId = null);

/// <summary>
/// Worker that runs `claude -p` inside the worktree, editing only (or just reading, for a question). It is the escalation
/// rung of the repair ladder and is also in the <see cref="WorkerRegistry"/>, where the router can pick it; the default
/// worker lists leave it out, so the lead only gets it when a request names it.
/// </summary>
public sealed class ClaudeWorker(
    ClaudeWorkerOptions options,
    RateLimitTelemetry telemetry,
    ClaudeLiveSessions live) : IWorker, IExecutableWorker, IWorkerDefaults, ISessionWorker, IResumableWorker
{
    public bool ResumesSessions => options.ResumeSessions;

    // A chat keeps its session through DirectAnswerer; this is the second round of a task, in the same worktree.
    public bool CanResume(WorkerSettings? settings) =>
        options.ResumeSessions && settings is { KeepSession: true, ChatMode: false };

    public bool SteersOnlyKeptSessions => options.LiveSessions;

    /// <summary>Kills the process parked for the session, which on Windows holds the task's worktree as its current folder.</summary>
    public void ForgetSession(string sessionId) => live.Forget(sessionId);

    public string? DefaultModel => options.Model;
    public string? DefaultEffort => null;

    /// <summary>Built-in tools the worker may use: file editing and search only, no shell, no network.</summary>
    internal const string AllowedTools = "Read,Edit,Write,Glob,Grep";

    /// <summary>Tools of a read-only task: nothing that changes a file.</summary>
    internal const string ReadOnlyTools = "Read,Glob,Grep";

    internal const string DeniedTools = "Bash,PowerShell,WebFetch,WebSearch";

    private const string DeniedToolsWithoutBash = "PowerShell,WebFetch,WebSearch";
    private const string DeniedToolsWithoutWebSearch = "Bash,PowerShell,WebFetch";

    private static readonly char[] ForbiddenPrefixChars =
    [
        ',', '(', ')', '*', ':', ';', '&', '|', '<', '>', '`', '$', '{', '}', '\'', '"',
        '\u2018', '\u2019', '\u201A', '\u201B', '\u201C', '\u201D', '\u201E', '\u201F',
    ];

    /// <summary>How long the CLI has to accept an interrupt before the run gives up and is restarted.</summary>
    private static readonly TimeSpan InterruptLimit = TimeSpan.FromSeconds(10);

    /// <summary>A question to the caller waits for an answer: longer than the CLI allows an MCP tool by default.</summary>
    private static readonly TimeSpan CapatazToolLimit = TimeSpan.FromMinutes(11);

    public string Name => "claude";

    /// <summary>Bills the runs to this Anthropic API key instead of the subscription (<see cref="AnthropicWorker"/>).</summary>
    internal string? ApiKey { get; init; }

    public string Executable => options.Executable;

    private static string? SanitizeCommandPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return null;
        var trimmed = prefix.Trim();
        if (trimmed.IndexOfAny(ForbiddenPrefixChars) >= 0 || trimmed.Any(char.IsControl))
            return null;
        return trimmed;
    }

    /// <summary>Builds the argument list. The prompt is sent on stdin, never as an argument.</summary>
    public static IReadOnlyList<string> BuildArguments(
        ClaudeWorkerOptions options, string workingDirectory, WorkerSettings? settings = null, bool readOnly = false, string? mcpConfigPath = null)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
        };
        // The answer is shown while it is written: the text also comes in chunks (stream_event lines).
        if (settings?.StreamText == true) args.Add("--include-partial-messages");
        if (settings?.ChatMode == true) readOnly = true;
        List<string> bashAllowed = !readOnly && settings?.Commands is { Prefixes.Count: > 0 } commands
            ? [.. commands.Prefixes
                .Select(SanitizeCommandPrefix)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .Select(static p => $"Bash({p}:*)")]
            : [];
        var allowBash = bashAllowed.Count > 0;
        var allowWebSearch = readOnly && options.AllowWebSearch && settings?.AllowWebSearch == true;
        var tools = readOnly
            ? (allowWebSearch ? ReadOnlyTools + ",WebSearch" : ReadOnlyTools)
            : (allowBash ? AllowedTools + ",Bash" : AllowedTools);
        var disallowedTools = allowBash
            ? DeniedToolsWithoutBash
            : allowWebSearch
                ? DeniedToolsWithoutWebSearch
                : DeniedTools;
        if (!readOnly) args.AddRange(["--permission-mode", "acceptEdits"]);
        args.AddRange(
        [
            "--restricted",
            "--tools", tools,
            "--disallowedTools", disallowedTools,
            "--add-dir", workingDirectory,
        ]);
        if (!string.IsNullOrWhiteSpace(settings?.ReadFolder)) args.AddRange(["--add-dir", settings.ReadFolder]);
        if (!options.ResumeSessions || settings?.KeepSession != true)
            args.Add("--no-session-persistence");
        else if (!string.IsNullOrWhiteSpace(settings.ResumeSession))
            args.AddRange(["--resume", settings.ResumeSession, "--fork-session"]);
        var hasMcp = !string.IsNullOrWhiteSpace(mcpConfigPath);
        // --safe-mode also switches off the servers of --mcp-config, so a run with MCP goes without it.
        if (options.Lean && !hasMcp) args.Add("--safe-mode");
        // Without --safe-mode the user's settings would load, with their hooks: each one runs at every start of the
        // CLI and costs seconds per message. The project's settings stay for the servers a user chose; a run that only got
        // the Capataz server did not choose any, so it loads none, and the hooks of the repository do not run.
        else if (options.Lean)
            args.AddRange(["--setting-sources",
                settings?.McpServers is { Count: > 0 } servers && servers.All(s => s.Name == McpAccess.CapatazServer) ? "" : "project"]);
        if (options.StablePrefix) args.AddRange(["--disable-slash-commands", "--strict-mcp-config"]);
        var allowedTools = new List<string>();
        if (hasMcp)
        {
            args.AddRange(["--mcp-config", mcpConfigPath!]);
            if (!options.StablePrefix) args.Add("--strict-mcp-config");
            allowedTools.AddRange(McpAccess.PreApproved(settings?.McpServers ?? []));
        }
        if (bashAllowed.Count > 0)
            allowedTools.AddRange(bashAllowed);
        if (allowedTools.Count > 0)
            args.AddRange(["--allowedTools", string.Join(",", allowedTools)]);
        if (hasMcp && settings?.McpApproval is not null)
        {
            // Without it, a tool that is not in --allowedTools is refused by the CLI.
            args.AddRange(["--permission-prompt-tool", McpAccess.ApprovalToolFullName]);
        }
        var model = string.IsNullOrWhiteSpace(settings?.Model) ? options.Model : settings.Model;
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model]);
        if (!string.IsNullOrWhiteSpace(options.FallbackModel)
            && !string.Equals(options.FallbackModel, model, StringComparison.OrdinalIgnoreCase))
            args.AddRange(["--fallback-model", options.FallbackModel]);
        if (options.MaxTurns is > 0)
            args.AddRange(["--max-turns", options.MaxTurns.Value.ToString(CultureInfo.InvariantCulture)]);
        if (!string.IsNullOrWhiteSpace(settings?.Effort)) args.AddRange(["--effort", settings.Effort]);
        if (options.MaxBudgetUsd is > 0)
            args.AddRange(["--max-budget-usd", options.MaxBudgetUsd.Value.ToString(CultureInfo.InvariantCulture)]);
        return args;
    }

    /// <summary>Serializes resolved MCP servers in the <c>--mcp-config</c> file format (<c>{"mcpServers":{...}}</c>).</summary>
    public static string BuildMcpConfigJson(IReadOnlyList<ResolvedMcpServer> servers, McpApprovalEndpoint? approval = null)
    {
        var mcpServers = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var server in servers)
        {
            var type = string.IsNullOrWhiteSpace(server.Type) ? "http" : server.Type.Trim();
            if (type.Equals("stdio", StringComparison.OrdinalIgnoreCase))
            {
                var entry = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["command"] = server.Command ?? "",
                };
                if (server.Args is { Count: > 0 }) entry["args"] = server.Args;
                if (server.Env is { Count: > 0 }) entry["env"] = new Dictionary<string, string>(server.Env, StringComparer.Ordinal);
                if (server.Name == McpAccess.CapatazServer) entry["timeout"] = (long)CapatazToolLimit.TotalMilliseconds;
                mcpServers[server.Name] = entry;
            }
            else
            {
                var entry = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["type"] = type,
                    ["url"] = server.Url ?? "",
                };
                if (server.Headers is { Count: > 0 }) entry["headers"] = new Dictionary<string, string>(server.Headers, StringComparer.Ordinal);
                mcpServers[server.Name] = entry;
            }
        }
        if (approval is not null)
        {
            mcpServers[McpAccess.ApprovalServer] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = "http",
                ["url"] = approval.Url,
                // Milliseconds. The default is 60 s, too short for a person; one minute more than Capataz itself waits.
                ["timeout"] = (long)(McpApprovalBroker.WaitLimit + TimeSpan.FromMinutes(1)).TotalMilliseconds,
                ["headers"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = $"Bearer {approval.Token}" },
            };
        }
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["mcpServers"] = mcpServers });
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"Claude executable '{options.Executable}' was not found on PATH.");
        workingDirectory = RealPath.Resolve(workingDirectory);

        if (UsesLiveSession(exe, settings))
            return await RunLiveAsync(exe, workingDirectory, prompt, timeLimit, onProgress, settings!, cancellationToken).ConfigureAwait(false);

        string? mcpConfigPath = null;
        try
        {
            if (settings?.McpServers is { Count: > 0 } mcpServers)
            {
                mcpConfigPath = Path.Combine(Path.GetTempPath(), $"capataz-mcp-{Guid.CreateVersion7():N}.json");
                await File.WriteAllTextAsync(mcpConfigPath, BuildMcpConfigJson(mcpServers, settings.McpApproval), cancellationToken).ConfigureAwait(false);
            }

            var chatMode = settings?.ChatMode == true;
            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments = BuildArguments(options, workingDirectory, settings, WorkerPrompts.IsReadOnly(prompt) || chatMode, mcpConfigPath),
                WorkingDirectory = workingDirectory,
                StandardInput = chatMode ? prompt : WorkerPrompts.EnsureEditOnly(prompt),
                // Force the subscription login; an API key in the environment would bill the API instead.
                Environment = ClaudeEnvironment.Overrides(stablePrefix: options.StablePrefix, apiKey: ApiKey),
            };

            var stdout = new System.Text.StringBuilder();
            var stderr = new System.Text.StringBuilder();
            using var call = telemetry?.BeginCall(Source);
            var result = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    (line.Stream == OutputStream.StdOut ? stdout : stderr).AppendLine(line.Text);
                    if (line.Stream == OutputStream.StdOut) ReportRateLimit(call, line.Text);
                    return onProgress(line);
                },
                timeLimit,
                cancellationToken).ConfigureAwait(false);

            if (result.TimedOut || result.Cancelled)
                return new WorkerResult(result.ExitCode, null, null, result.TimedOut, result.Cancelled, result.Duration, Quota: call?.Delta);

            var parsed = Parse(stdout.ToString(), stderr.ToString());
            var exitCode = result.ExitCode;
            if (parsed.IsError && exitCode == 0) exitCode = 1;
            var keep = options.ResumeSessions && settings?.KeepSession == true;
            var resumed = keep && !string.IsNullOrWhiteSpace(settings?.ResumeSession);
            var unusable = resumed && exitCode != 0 && IsSessionUnusable(stdout.ToString(), stderr.ToString());
            // A session that cannot be resumed is retried with a new one, before any word about the login.
            var failure = unusable ? null : FailureOf(parsed);
            if (failure is not null && exitCode == 0) exitCode = 1;
            // A resumed session reports what it had cost before along with this run.
            var cost = parsed.CostUsd;
            if (resumed && cost is { } reported)
                cost = Math.Max(0, reported - live.TotalOf(settings!.ResumeSession));
            if (keep)
                live.RecordTotal(parsed.SessionId, parsed.CostUsd);
            // The per-run cost cap ends the run like a step limit: what it changed is kept and verification decides.
            return new WorkerResult(exitCode, parsed.Tokens, parsed.Message, false, false, result.Duration, cost,
                StepLimitHit: parsed.BudgetHit, FailureReason: failure, Quota: call?.Delta,
                SessionId: keep ? parsed.SessionId : null,
                SessionCompacted: IsSessionCompacted(stdout.ToString()),
                SessionUnusable: unusable);
        }
        finally
        {
            if (mcpConfigPath is not null)
            {
                try { File.Delete(mcpConfigPath); } catch (IOException) { /* best effort */ } catch (UnauthorizedAccessException) { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// A chat message or a task run that keeps its session goes to a live process (see <see cref="ClaudeLiveSessions"/>).
    /// Not when approvals cannot follow the process from one run to the next, nor for a script wrapper the pool cannot start.
    /// </summary>
    private bool UsesLiveSession(string exe, WorkerSettings? settings) =>
        options.LiveSessions && options.ResumeSessions
        && settings is { KeepSession: true }
        && (settings.McpApproval is null || settings.McpApproval.Adopt is not null)
        && !exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
        && !exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What a live process was started with, apart from what changes on every run (the temporary MCP file, the
    /// approval secret, the session to resume): two runs with the same fingerprint can share the process.
    /// </summary>
    public static string LiveFingerprint(string exe, string workingDirectory, IReadOnlyList<string> args, WorkerSettings settings)
    {
        var kept = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "--mcp-config" or "--resume") { i++; continue; }
            if (args[i] == "--fork-session") continue;
            kept.Add(args[i]);
        }
        var mcp = settings.McpServers is { Count: > 0 } servers
            ? BuildMcpConfigJson(servers, settings.McpApproval is { } a ? a with { Token = "", Adopt = null } : null)
            : "";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new object[] { exe, workingDirectory, kept, mcp });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    /// <summary>How a live process is started: the arguments of a run plus <c>--input-format stream-json</c>.</summary>
    private System.Diagnostics.ProcessStartInfo LiveStartInfo(
        string exe, string workingDirectory, WorkerSettings settings, string? configPath, bool readOnly)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { WorkingDirectory = workingDirectory };
        foreach (var arg in BuildArguments(options, workingDirectory, settings, readOnly, configPath))
            psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add("--input-format");
        psi.ArgumentList.Add("stream-json");
        foreach (var (key, value) in ClaudeEnvironment.Overrides(stablePrefix: options.StablePrefix))
        {
            if (value is null) psi.Environment.Remove(key);
            else psi.Environment[key] = value;
        }
        return psi;
    }

    /// <summary>
    /// Starts, without a prompt, the process the first chat message of a new conversation would start with
    /// <paramref name="settings"/> in <paramref name="workingDirectory"/>, and parks it under
    /// <paramref name="workspaceKey"/> for <see cref="ClaudeLiveSessions.WarmIdle"/>. With servers that ask the user,
    /// <see cref="WorkerSettings.McpApproval"/> carries a secret no job owns yet. Never throws; true when a process was started.
    /// </summary>
    public bool Warm(string workspaceKey, string workingDirectory, WorkerSettings settings)
    {
        try
        {
            if (!options.LiveSessions || !options.ResumeSessions)
                return false;
            var exe = ExecutableResolver.Resolve(options.Executable);
            if (exe is null)
                return false;
            workingDirectory = RealPath.Resolve(workingDirectory);
            settings = settings with { ChatMode = true, KeepSession = true, ResumeSession = null };
            if (!UsesLiveSession(exe, settings))
                return false;
            var baseArgs = BuildArguments(options, workingDirectory, settings, readOnly: true,
                settings.McpServers is { Count: > 0 } ? "mcp" : null);
            var fingerprint = LiveFingerprint(exe, workingDirectory, baseArgs, settings);
            return live.Warm(workspaceKey, fingerprint, () =>
            {
                string? configPath = null;
                try
                {
                    if (settings.McpServers is { Count: > 0 } servers)
                    {
                        configPath = Path.Combine(Path.GetTempPath(), $"capataz-mcp-{Guid.CreateVersion7():N}.json");
                        File.WriteAllText(configPath, BuildMcpConfigJson(servers, settings.McpApproval));
                    }
                    // The secret belongs to no job yet: the first message adopts it, as the next turn of a conversation does.
                    return live.Start(LiveStartInfo(exe, workingDirectory, settings, configPath, readOnly: true), fingerprint,
                        configPath, settings.McpApproval?.Token);
                }
                catch
                {
                    if (configPath is not null) { try { File.Delete(configPath); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                    throw;
                }
            }, ClaudeLiveSessions.WarmIdle);
        }
        catch
        {
            return false;
        }
    }

    private async Task<WorkerResult> RunLiveAsync(
        string exe, string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
        WorkerSettings settings, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var readOnly = settings.ChatMode || WorkerPrompts.IsReadOnly(prompt);
        // Only a task takes corrections in its running process; a chat has none.
        var steering = settings.ChatMode ? null : settings.Steering;
        // The arguments it would have without the session to resume: a reused process already holds that session.
        var baseArgs = BuildArguments(options, workingDirectory, settings with { ResumeSession = null }, readOnly,
            settings.McpServers is { Count: > 0 } ? "mcp" : null);
        var fingerprint = LiveFingerprint(exe, workingDirectory, baseArgs, settings);
        var process = live.Take(settings.ResumeSession, fingerprint);
        // The first message of a conversation may find the process warmed for it; a later one resumes a session.
        // A task never takes a process warmed for a chat.
        if (process is null && settings.ChatMode && string.IsNullOrWhiteSpace(settings.ResumeSession))
            process = live.TakeWarm(settings.WarmKey, fingerprint);
        var reused = process is not null;
        if (process is null)
        {
            string? configPath = null;
            if (settings.McpServers is { Count: > 0 } servers)
            {
                configPath = Path.Combine(Path.GetTempPath(), $"capataz-mcp-{Guid.CreateVersion7():N}.json");
                await File.WriteAllTextAsync(configPath, BuildMcpConfigJson(servers, settings.McpApproval), cancellationToken).ConfigureAwait(false);
            }
            var psi = LiveStartInfo(exe, workingDirectory, settings, configPath, readOnly);
            try
            {
                process = live.Start(psi, fingerprint, configPath, settings.McpApproval?.Token);
                // A new process that resumes a session starts its total from what that session had cost.
                process.LastTotalCost = live.TotalOf(settings.ResumeSession);
            }
            catch
            {
                if (configPath is not null) { try { File.Delete(configPath); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                throw;
            }
        }

        // A reused process carries the secret of the run that started it: this run answers its requests.
        using var adopted = reused && settings.McpApproval?.Adopt is { } adopt && process.ApprovalToken is { } token
            ? adopt(token)
            : null;
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        using var call = telemetry?.BeginCall(Source);
        process.BeginRun(line =>
        {
            lock (stderr) stderr.AppendLine(line.Text);
            return onProgress(line);
        });
        var healthy = false;
        // Every turn of the run counts: a correction adds one. The CLI adds up the cost over the whole life of the process.
        TokenUsage? tokens = null;
        decimal? totalCost = null;
        // The interrupt sent and not yet followed by the result of its turn, and the limit to accept it.
        string? interrupt = null;
        CancellationTokenSource? acceptance = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeLimit);
            var ended = false;
            // A correction was taken up and its turn has not answered yet.
            var correcting = false;
            // The correction cannot be applied in this process: the run returns and starts again with it.
            var restart = false;
            try
            {
                var message = UserMessage(settings.ChatMode ? prompt : WorkerPrompts.EnsureEditOnly(prompt));
                if (!await process.WriteLineAsync(message, limit.Token).ConfigureAwait(false))
                    ended = true;
                else
                    steering?.Accept(SteerMethods.TurnInterrupt);
                while (!ended)
                {
                    string? line;
                    if (steering is not null && interrupt is null)
                    {
                        var (steered, next) = await ReadLineOrCorrectionAsync(process, steering, limit.Token).ConfigureAwait(false);
                        if (steered)
                        {
                            interrupt = $"capataz-{Guid.CreateVersion7():N}";
                            correcting = true;
                            acceptance = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                            acceptance.CancelAfter(InterruptLimit);
                            if (!await process.WriteLineAsync(InterruptRequest(interrupt), acceptance.Token).ConfigureAwait(false))
                                ended = true;
                            continue;
                        }
                        line = next;
                    }
                    else
                    {
                        line = await process.ReadLineAsync(acceptance?.Token ?? limit.Token).ConfigureAwait(false);
                    }
                    if (line is null) { ended = true; break; }
                    stdout.AppendLine(line);
                    ReportRateLimit(call, line);
                    await onProgress(new OutputLine(OutputStream.StdOut, line)).ConfigureAwait(false);
                    if (acceptance is not null && interrupt is not null && InterruptAccepted(line, interrupt) is { } accepted)
                    {
                        if (!accepted) { restart = true; break; }
                        acceptance.Dispose();
                        acceptance = null;
                        continue;
                    }
                    // The keys of the line come in no fixed order: "type" is not always first.
                    if (!line.Contains("\"type\":\"result\"", StringComparison.Ordinal) || !IsLine(line, "result"))
                        continue;
                    var turn = Parse(line);
                    if (turn.Tokens is { } used)
                        tokens = tokens?.Add(used) ?? used;
                    totalCost = turn.CostUsd ?? totalCost;
                    // Recorded per turn: a run that ends on a restart has already spent it in this session.
                    live.RecordTotal(turn.SessionId, turn.CostUsd);
                    if (interrupt is null)
                    {
                        correcting = false;
                        if (steering is null || steering.TryFinish())
                            break;
                    }
                    // The turn was interrupted, or a correction arrived as it ended: it goes as the next message.
                    interrupt = null;
                    acceptance?.Dispose();
                    acceptance = null;
                    var corrections = new List<string>();
                    while (steering!.Corrections.TryRead(out var correction))
                        corrections.Add(correction);
                    correcting = true;
                    var correctionMessage = UserMessage(WorkerSteering.CorrectionTurn(string.Join("\n", corrections), readOnly));
                    if (!await process.WriteLineAsync(correctionMessage, limit.Token).ConfigureAwait(false))
                        ended = true;
                }
            }
            catch (OperationCanceledException) when (acceptance is { IsCancellationRequested: true } && !limit.IsCancellationRequested)
            {
                restart = true;
            }
            catch (OperationCanceledException)
            {
                var cancelled = cancellationToken.IsCancellationRequested;
                return new WorkerResult(-1, tokens, null, TimedOut: !cancelled, Cancelled: cancelled, stopwatch.Elapsed, RunCost(process, totalCost),
                    Quota: call?.Delta);
            }

            // A process that died takes no correction: one that waits, or was being applied, is not lost.
            if (ended && steering is not null)
                restart = correcting || !steering.TryFinish();
            if (restart)
            {
                steering!.Restart();
                return new WorkerResult(-1, tokens, null, TimedOut: false, Cancelled: true, stopwatch.Elapsed, RunCost(process, totalCost),
                    Quota: call?.Delta);
            }

            string errText;
            lock (stderr) errText = stderr.ToString();
            var output = stdout.ToString();
            var parsed = Parse(output, ended ? errText + "\n" + process.ErrorTail() : errText);
            var exitCode = parsed.IsError || ended ? 1 : 0;
            var cost = RunCost(process, totalCost);
            var compacted = IsSessionCompacted(output);
            var resumed = !reused && !string.IsNullOrWhiteSpace(settings.ResumeSession);
            var unusable = resumed && exitCode != 0 && IsSessionUnusable(output, errText);
            var failure = unusable ? null : FailureOf(parsed);
            if (failure is not null) exitCode = 1;
            healthy = exitCode == 0 && !compacted && process.IsAlive;
            if (healthy)
            {
                // Detached before it is parked: the next run may take it at once.
                process.EndRun();
                live.Park(parsed.SessionId, process, TimeSpan.FromSeconds(options.LiveIdleSeconds));
            }
            return new WorkerResult(exitCode, tokens, parsed.Message, false, false, stopwatch.Elapsed, cost,
                StepLimitHit: parsed.BudgetHit, FailureReason: failure, Quota: call?.Delta,
                SessionId: parsed.SessionId,
                SessionCompacted: compacted,
                SessionUnusable: unusable);
        }
        finally
        {
            acceptance?.Dispose();
            if (!healthy)
                process.Dispose();
        }
    }

    /// <summary>What the run cost: the total the CLI reported less what the process had cost before it.</summary>
    private static decimal? RunCost(ClaudeLiveProcess process, decimal? totalCost)
    {
        if (totalCost is not { } total) return null;
        var cost = Math.Max(0, total - process.LastTotalCost);
        process.LastTotalCost = total;
        return cost;
    }

    private static string UserMessage(string text) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["type"] = "user",
        ["message"] = new Dictionary<string, object> { ["role"] = "user", ["content"] = text },
    });

    private static string InterruptRequest(string requestId) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["type"] = "control_request",
        ["request_id"] = requestId,
        ["request"] = new Dictionary<string, object> { ["subtype"] = "interrupt" },
    });

    /// <summary>Whether the CLI took the interrupt; null for a line that is not its answer.</summary>
    private static bool? InterruptAccepted(string line, string requestId)
    {
        if (!line.Contains("control_response", StringComparison.Ordinal) || !IsLine(line, "control_response"))
            return null;
        using var doc = JsonDocument.Parse(line);
        if (!doc.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("request_id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != requestId)
            return null;
        return response.TryGetProperty("subtype", out var subtype) && subtype.ValueKind == JsonValueKind.String
            && subtype.GetString() == "success";
    }

    /// <summary>The next line of the process, or (true, null) when a correction arrived first. A line is never lost.</summary>
    private static async Task<(bool Steered, string? Line)> ReadLineOrCorrectionAsync(
        ClaudeLiveProcess process, WorkerSteering steering, CancellationToken ct)
    {
        if (steering.Corrections.TryPeek(out _))
            return (true, null);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = process.ReadLineAsync(wait.Token).AsTask();
        var correction = steering.Corrections.WaitToReadAsync(wait.Token).AsTask();
        await Task.WhenAny(read, correction).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        try
        {
            // The line may have arrived meanwhile; a cancelled read keeps it for the next call.
            return (false, await read.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (true, null);
        }
    }

    /// <summary>Result subtype of a run stopped by <c>--max-budget-usd</c>.</summary>
    internal const string BudgetSubtype = "error_max_budget_usd";

    /// <summary>Message of a run stopped by its per-run cost cap; <see cref="FailureClassifier"/> reads it as a step limit.</summary>
    public const string BudgetCapMessage = "claude per-run budget cap reached (--max-budget-usd)";

    /// <summary>Longest message that can be only the CLI's notice to sign in, not an answer that quotes it.</summary>
    private const int LoginNoticeMaxChars = 300;

    /// <summary>
    /// The cause of a run the CLI refused before the agent started; null for any other end. An answer may quote the same
    /// words, so without an error it counts only when no token was used and the whole message is short.
    /// </summary>
    public static string? FailureOf(ClaudeWorkerOutput output)
    {
        if (!WorkerFailures.SaysLoginExpired(output.Message))
            return null;
        var notice = output.IsError
            || (output.Message!.Length <= LoginNoticeMaxChars
                && (output.Tokens is not { } tokens || tokens.InputTokens + tokens.OutputTokens == 0));
        return notice ? WorkerFailures.ClaudeLoginExpired : null;
    }

    /// <summary>Parses the result line of `claude -p --output-format stream-json` or the single JSON of `json`. Never throws.</summary>
    public static ClaudeWorkerOutput Parse(string output, string? stderr = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(ExtractResultJson(output));
        }
        catch (JsonException)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? output : stderr;
            return new ClaudeWorkerOutput(true, Clip($"Claude output was not JSON: {detail}"), null, null);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ClaudeWorkerOutput(true, "Claude output was not a JSON object.", null, null);
            if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() != "result")
                return new ClaudeWorkerOutput(true, "Claude stream ended without a result line.", null, null);

            var isError = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
            var message = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var budgetHit = root.TryGetProperty("subtype", out var st) && st.ValueKind == JsonValueKind.String
                && st.GetString() == BudgetSubtype;
            if (budgetHit)
            {
                isError = true;
                var detail = root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array
                    ? string.Join("; ", errs.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()))
                    : "";
                message = detail.Length > 0 ? $"{BudgetCapMessage}: {Clip(detail)}" : BudgetCapMessage;
            }

            TokenUsage? tokens = null;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                tokens = Tokens(u);
            }

            decimal? cost = null;
            if (root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number)
                cost = c.GetDecimal();

            var sessionId = root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String
                ? WorkerValues.Clean(sid.GetString())
                : null;

            return new ClaudeWorkerOutput(isError, message, tokens, cost, budgetHit, sessionId);
        }
    }

    /// <summary>Whether the CLI compacted the session during the run (a <c>system/compact_boundary</c> line).</summary>
    public static bool IsSessionCompacted(string stdout) =>
        stdout.Split('\n').Any(line => line.Contains("compact_boundary", StringComparison.Ordinal)
            && IsLine(line, "system", "compact_boundary"));

    /// <summary>
    /// Whether a failed resumed run says the session cannot be used (gone, or from another account). A run with a tool
    /// result had already started, so the same words there come from what the agent read.
    /// </summary>
    public static bool IsSessionUnusable(string stdout, string? stderr = null)
    {
        if (stdout.Split('\n').Any(line => line.Contains("tool_result", StringComparison.Ordinal) && IsLine(line, "user")))
            return false;
        var output = stdout + "\n" + stderr;
        return UnusableSessionMarkers.Any(marker => output.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] UnusableSessionMarkers =
        ["No conversation found", "session not found", "No session found", "This session was started with"];

    private static bool IsLine(string line, string type, string? subtype = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == type
                && (subtype is null || root.TryGetProperty("subtype", out var s) && s.ValueKind == JsonValueKind.String
                    && s.GetString() == subtype);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The tokens of a Claude <c>usage</c> object. The cache write is split into 5-minute and 1-hour writes when the
    /// object carries <c>cache_creation</c> (the two are priced differently); otherwise the split stays null.
    /// </summary>
    public static TokenUsage Tokens(JsonElement usage)
    {
        var input = Long(usage, "input_tokens");
        var create = Long(usage, "cache_creation_input_tokens");
        var read = Long(usage, "cache_read_input_tokens");
        long? write5m = null, write1h = null;
        if (usage.TryGetProperty("cache_creation", out var cc) && cc.ValueKind == JsonValueKind.Object)
        {
            write5m = Long(cc, "ephemeral_5m_input_tokens");
            write1h = Long(cc, "ephemeral_1h_input_tokens");
        }
        return new TokenUsage(input + create + read, read, create, Long(usage, "output_tokens"), 0, write5m, write1h);
    }

    private static long Long(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    /// <summary>
    /// The JSON to parse: the last line whose <c>type</c> is "result" (stream-json), else the last line starting with '{'
    /// (old `json` output, possibly after noise).
    /// </summary>
    public static string ExtractResultJson(string output)
    {
        var text = output.Trim();
        var lines = text.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var l = lines[i].Trim();
            if (!l.StartsWith('{') || !l.Contains("result", StringComparison.Ordinal)) continue;
            try
            {
                using var d = JsonDocument.Parse(l);
                if (d.RootElement.ValueKind == JsonValueKind.Object
                    && d.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    && t.GetString() == "result")
                    return l;
            }
            catch (JsonException)
            {
            }
        }
        if (text.StartsWith('{')) return text;
        return lines.Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{')) ?? text;
    }

    /// <summary>Reads a `rate_limit_event` line (five_hour / seven_day utilization) and reports it; any other line is ignored.</summary>
    public static void ReportRateLimit(RateLimitTelemetry? telemetry, string line)
    {
        if (telemetry is null) return;
        var snapshot = ParseRateLimit(line, telemetry.Latest(Source));
        if (snapshot is not null) telemetry.Report(snapshot);
    }

    /// <summary>As <see cref="ReportRateLimit(RateLimitTelemetry?, string)"/>, also keeping the reading on the call for its quota delta.</summary>
    public static void ReportRateLimit(RateLimitCall? call, string line)
    {
        if (call is null) return;
        var snapshot = ParseRateLimit(line, call.Previous);
        if (snapshot is not null) call.Report(snapshot);
    }

    internal const string Source = "claude";

    /// <summary>The snapshot of a `rate_limit_event` line, keeping the values of <paramref name="previous"/> for windows the event omits.</summary>
    public static RateLimitSnapshot? ParseRateLimit(string line, RateLimitSnapshot? previous = null)
    {
        if (!line.Contains("rate_limit_event", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var t) || t.GetString() != "rate_limit_event"
                || !root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object)
                return null;

            double? five = previous?.FiveHourUtilization, seven = previous?.SevenDayUtilization;
            var fiveReset = previous?.FiveHourResetsAt;
            var sevenReset = previous?.SevenDayResetsAt;
            if (info.TryGetProperty("unifiedWindows", out var windows) && windows.ValueKind == JsonValueKind.Object)
            {
                Window(windows, "five_hour", ref five, ref fiveReset);
                Window(windows, "seven_day", ref seven, ref sevenReset);
            }
            if (info.TryGetProperty("rateLimitType", out var rt) && rt.ValueKind == JsonValueKind.String
                && info.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number)
            {
                if (rt.GetString() == "five_hour") five = u.GetDouble();
                else if (rt.GetString() == "seven_day") seven = u.GetDouble();
            }
            return new RateLimitSnapshot(Source, five, seven, fiveReset, sevenReset, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Window(JsonElement windows, string name, ref double? utilization, ref DateTimeOffset? resetsAt)
    {
        if (!windows.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return;
        if (w.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number) utilization = u.GetDouble();
        if (w.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var secs))
            resetsAt = DateTimeOffset.FromUnixTimeSeconds(secs);
    }

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }
}
