using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>Accumulates the facts Capataz needs from a `codex exec --json` stream.</summary>
public sealed class CodexRunAccumulator
{
    public TokenUsage? Usage { get; private set; }
    public string? FinalMessage { get; private set; }
    public bool TurnCompleted { get; private set; }
    public string? Error { get; private set; }
    public string? ThreadId { get; private set; }
    public int EventCount { get; private set; }

    /// <summary>Feeds one stdout line. Non-JSON lines are ignored.</summary>
    public void Add(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeEl))
                return;
            EventCount++;
            switch (typeEl.GetString())
            {
                case "thread.started":
                    ThreadId = GetString(root, "thread_id");
                    break;
                case "item.completed":
                    if (root.TryGetProperty("item", out var item)
                        && GetString(item, "type") == "agent_message"
                        && GetString(item, "text") is { } text)
                        FinalMessage = text;
                    break;
                case "turn.completed":
                    TurnCompleted = true;
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        var u = new TokenUsage(
                            GetLong(usage, "input_tokens"),
                            GetLong(usage, "cached_input_tokens"),
                            GetLong(usage, "cache_write_input_tokens"),
                            GetLong(usage, "output_tokens"),
                            GetLong(usage, "reasoning_output_tokens"));
                        Usage = Usage is null ? u : Usage.Add(u);
                    }
                    break;
                case "turn.failed":
                    Error = root.TryGetProperty("error", out var err) ? GetString(err, "message") ?? err.ToString() : "turn failed";
                    break;
                case "error":
                    Error = GetString(root, "message") ?? "error";
                    break;
            }
        }
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

public sealed class CodexWorkerOptions
{
    /// <summary>Executable name or path. On Windows "codex" resolves to the npm shim codex.cmd.</summary>
    public string Executable { get; set; } = "codex";

    /// <summary>Price used to estimate the cost of a run; null = no estimate.</summary>
    public ModelPrice? Price { get; set; }

    /// <summary>Runs through a warm `codex app-server` process instead of spawning `codex exec` per execution.</summary>
    public bool UseAppServer { get; set; }

    /// <summary>Seconds the app-server process stays alive without use.</summary>
    public int AppServerIdleSeconds { get; set; } = 600;

    /// <summary>
    /// With <see cref="UseAppServer"/>: runs that carry a <see cref="WorkerSettings.Session"/> continue the session's
    /// thread in the same folder. Without the app-server every run stays a fresh `codex exec --ephemeral`.
    /// </summary>
    public bool ReuseThreads { get; set; } = true;
}

/// <summary>
/// Runs `codex exec --json --sandbox workspace-write -C &lt;dir&gt; -` with the prompt on stdin; a read-only prompt
/// uses the read-only sandbox. With <see cref="CodexWorkerOptions.UseAppServer"/> and a client, each execution is an
/// ephemeral thread on the shared app-server process, or the job's thread in the same folder when
/// <see cref="CodexWorkerOptions.ReuseThreads"/> and the run carries a <see cref="WorkerSettings.Session"/>.
/// </summary>
public sealed class CodexWorker(
    CodexWorkerOptions options,
    TimeProvider timeProvider,
    CodexAppServerClient? appServer = null) : IWorker, IExecutableWorker, IResumableWorker
{
    private const int ErrorTailLines = 5;
    private const int ErrorTailChars = 600;
    private const string StdinNotice = "Reading additional input from stdin";

    /// <summary>The provider keys a codex process keeps: it may be logged in with one of them.</summary>
    internal static readonly string[] KeyVariables = ["OPENAI_API_KEY", "CODEX_API_KEY"];

    public string Name => "codex";

    public string Executable => options.Executable;

    /// <summary>True when runs given a <see cref="WorkerSettings.Session"/> may continue the session's thread.</summary>
    public bool ReusesThreads => options.UseAppServer && options.ReuseThreads && appServer is not null;

    /// <summary>Only a kept thread of an app-server that outlives the run can be continued.</summary>
    public bool CanResume(WorkerSettings? settings) =>
        ReusesThreads && options.AppServerIdleSeconds > 0
        && settings is { ChatMode: false } && !string.IsNullOrWhiteSpace(settings.Session);

    /// <summary>The job ended: its kept threads are forgotten.</summary>
    public void EndSession(string session) => appServer?.ForgetSession(session);

    /// <summary>Builds the argument list. The prompt is sent on stdin (the trailing "-").</summary>
    public static IReadOnlyList<string> BuildArguments(
        string workingDirectory, WorkerSettings? settings = null, bool readOnly = false)
    {
        var args = new List<string>
        {
            "exec", "--json", "--ephemeral",
            "--sandbox", readOnly ? "read-only" : "workspace-write",
            "-C", workingDirectory,
        };
        // A chat may run in a folder of Capataz's own, where codex refuses to start without it.
        if (settings?.ChatMode == true) args.Add("--skip-git-repo-check");
        if (!string.IsNullOrWhiteSpace(settings?.Model)) args.AddRange(["-m", settings.Model]);
        if (!string.IsNullOrWhiteSpace(settings?.Effort)) args.AddRange(["-c", $"model_reasoning_effort={settings.Effort}"]);
        args.Add("-");
        return args;
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        prompt = WorkerPrompts.ForRun(prompt, settings);
        // The Codex sandbox refuses a working directory that resolves to a different real path.
        if (options.UseAppServer && appServer is not null)
            return await RunViaAppServerAsync(
                RealPath.Resolve(workingDirectory), prompt, timeLimit, onProgress, cancellationToken, settings).ConfigureAwait(false);

        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"Codex executable '{options.Executable}' was not found on PATH.");
        workingDirectory = RealPath.Resolve(workingDirectory);

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(workingDirectory, settings, WorkerPrompts.IsReadOnly(prompt)),
            WorkingDirectory = workingDirectory,
            StandardInput = prompt,
            Environment = WorkerEnvironment.Overrides(KeyVariables, workingDirectory),
        };

        var acc = new CodexRunAccumulator();
        var errors = new Queue<string>();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line.Stream == OutputStream.StdOut)
                    acc.Add(line.Text);
                else if (!string.IsNullOrWhiteSpace(line.Text)
                         && !line.Text.Contains(StdinNotice, StringComparison.Ordinal))
                {
                    errors.Enqueue(line.Text.Trim());
                    if (errors.Count > ErrorTailLines) errors.Dequeue();
                }

                return onProgress(line);
            },
            timeLimit,
            cancellationToken).ConfigureAwait(false);

        // The error of the stream goes in the tail too: with a final message already written it would be lost, and a
        // run that ended on the quota would read as a delivery.
        var tail = string.Join(' ', (acc.Error is { } streamError ? new[] { streamError } : []).Concat(errors));
        return new WorkerResult(
            result.ExitCode,
            acc.Usage,
            acc.FinalMessage ?? acc.Error,
            result.TimedOut,
            result.Cancelled,
            result.Duration,
            EstimatedCostUsd: EstimateCost(acc.Usage),
            ErrorTail: tail.Length > 0 ? Truncate(tail) : null);
    }

    private async Task<WorkerResult> RunViaAppServerAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings)
    {
        var keep = settings is { KeepSession: true } && CanResume(settings);
        var resume = keep ? WorkerValues.Clean(settings!.ResumeSession) : null;
        string? threadId = null;
        var lost = false;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var turn = await appServer!.RunTurnAsync(
            workingDirectory,
            prompt,
            WorkerPrompts.IsReadOnly(prompt),
            options.ReuseThreads || settings?.Session is null ? settings : settings with { Session = null },
            line =>
            {
                if (keep && threadId is null && (threadId = ThreadOf(line)) is not null
                    && resume is not null && threadId != resume)
                {
                    // The kept thread is gone and the client opened another one, which never saw the request.
                    lost = true;
                    run.Cancel();
                }

                return onProgress(new OutputLine(OutputStream.StdOut, line));
            },
            timeLimit,
            run.Token).ConfigureAwait(false);

        if (lost && !cancellationToken.IsCancellationRequested)
            return new WorkerResult(1, turn.Tokens, null, false, false, turn.Duration,
                EstimatedCostUsd: EstimateCost(turn.Tokens), SessionUnusable: true);

        var exitCode = turn.TimedOut || turn.Cancelled ? -1 : turn.Completed ? 0 : 1;
        return new WorkerResult(
            exitCode,
            turn.Tokens,
            turn.FinalMessage ?? turn.Error,
            turn.TimedOut,
            turn.Cancelled,
            turn.Duration,
            EstimatedCostUsd: EstimateCost(turn.Tokens),
            ErrorTail: turn.Completed || turn.Error is null ? null : Truncate(turn.Error),
            SessionId: keep && turn.Completed ? threadId : null);
    }

    /// <summary>The <c>params.threadId</c> of an app-server notification; null when the line has none.</summary>
    private static string? ThreadOf(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("threadId", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string text) =>
        text.Length <= ErrorTailChars ? text : text[..ErrorTailChars] + "…";

    private decimal? EstimateCost(TokenUsage? usage)
    {
        if (options.Price is not { } price || usage is null)
            return null;
        // Codex counts the cached tokens inside input_tokens.
        return PriceCalculator.Cost(
            price,
            usage.CachedInputTokens,
            Math.Max(0, usage.InputTokens - usage.CachedInputTokens),
            usage.OutputTokens,
            (timeProvider ?? TimeProvider.System).GetUtcNow());
    }
}
