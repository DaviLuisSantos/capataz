using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>Accumulates the facts Capataz needs from a `dsh --json` stream.</summary>
public sealed class DshRunAccumulator(ModelPrice? price = null)
{
    public string? SessionId { get; private set; }
    public TokenUsage? Usage { get; private set; }
    public int Steps { get; private set; }
    public decimal? EstimatedCostUsd { get; private set; }
    public string? FinalMessage { get; private set; }
    public bool FinalSeen { get; private set; }
    public bool Completed { get; private set; }
    public string? FinalReason { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Feeds one stdout line, stamped with the time it was seen. Non-JSON lines are ignored.</summary>
    public void Add(string line, DateTimeOffset at)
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
            if (root.ValueKind != JsonValueKind.Object)
                return;
            switch (GetString(root, "type"))
            {
                case "session":
                    SessionId = GetString(root, "sessionId");
                    break;
                case "text":
                    if (GetString(root, "text") is { } text)
                        FinalMessage = text;
                    break;
                case "status" when GetString(root, "phase") == "step_end":
                    Steps++;
                    if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        var fresh = GetLong(u, "inputTokens");
                        var cacheRead = GetLong(u, "cacheReadTokens");
                        var output = GetLong(u, "outputTokens");
                        var step = new TokenUsage(fresh + cacheRead, cacheRead, GetLong(u, "cacheWriteTokens"), output, 0);
                        Usage = Usage is null ? step : Usage.Add(step);
                        if (price is not null)
                            EstimatedCostUsd = (EstimatedCostUsd ?? 0m)
                                + PriceCalculator.Cost(price, cacheRead, fresh, output, at);
                    }
                    break;
                case "status" when GetString(root, "phase") == "turn_end":
                    if (root.TryGetProperty("reason", out var tr) && tr.ValueKind == JsonValueKind.Object
                        && GetString(tr, "kind") == "error")
                    {
                        Error ??= FormatReasonError(tr);
                    }
                    break;
                case "final":
                    FinalSeen = true;
                    // The final event's text, when present, is the answer; otherwise the last text event stands.
                    if (GetString(root, "text") is { Length: > 0 } finalText)
                        FinalMessage = finalText;
                    FinalReason = GetString(root, "reason");
                    var reasonIsObject = root.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.Object;
                    if (reasonIsObject)
                    {
                        FinalReason = GetString(rs, "kind");
                        if (FinalReason == "error")
                            Error = FormatReasonError(rs) ?? Error;
                    }
                    Completed = reasonIsObject
                        ? FinalReason == "completed"
                        : root.TryGetProperty("completed", out var c) && (c.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            ? c.GetBoolean()
                            : GetString(root, "status") is { } st
                                ? st == "completed"
                                : FinalReason is null or "completed";
                    break;
            }
        }
    }

    private static string? FormatReasonError(JsonElement reasonObj)
    {
        if (!reasonObj.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object)
            return null;
        var message = GetString(err, "message");
        var code = GetString(err, "code");
        var status = GetLong(err, "status");
        if (string.IsNullOrWhiteSpace(message) && string.IsNullOrWhiteSpace(code))
            return null;
        var prefix = !string.IsNullOrWhiteSpace(code)
            ? status > 0 ? $"{code} ({status})" : code
            : status > 0 ? $"HTTP {status}" : null;
        return prefix is null ? message : string.IsNullOrWhiteSpace(message) ? prefix : $"{prefix}: {message}";
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

/// <summary>
/// Runs `dsh --profile headless --json ...` with the prompt on stdin. With <paramref name="balance"/>, an account read as
/// empty fails the run at once, before dsh starts, with the same reason the provider would give.
/// </summary>
public sealed class DshWorker(
    DshOptions options,
    TimeProvider time,
    IWorkerBalance balance)
    : IWorker, IExecutableWorker, IWorkerDefaults
{
    /// <summary>Reason of a run refused by the balance check; it matches <see cref="WorkerFailures.SaysOutOfCredit"/>.</summary>
    public const string EmptyBalance = "dsh: insufficient balance (DeepSeek account read as empty before the run)";

    public string? DefaultModel => options.Model;
    public string? DefaultEffort => null;

    /// <summary>Restriction of the dsh process (Sandbox); null or mode off changes nothing.</summary>
    public SandboxOptions? Sandbox { get; init; }

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// The variable configured for the DeepSeek key. The server sets it at start, for the lead and the completion,
    /// which get no <see cref="DshOptions"/>.
    /// </summary>
    public static string ConfiguredKeyVariable { get; set; } = new DshOptions().ApiKeyVariable;

    /// <summary>The environment of a dsh process: of the provider keys, only the one dsh reads stays.</summary>
    internal static Dictionary<string, string?> ProcessEnvironment(string workingDirectory, string? keyVariable = null) =>
        WorkerEnvironment.Overrides(
            [string.IsNullOrWhiteSpace(keyVariable) ? ConfiguredKeyVariable : keyVariable.Trim()], workingDirectory);

    public string Name => "dsh";

    public string Executable => options.Executable;

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"DSH executable '{options.Executable}' was not found on PATH.");
        if (balance is not null
            && await balance.CheckAsync(Name, cancellationToken).ConfigureAwait(false) == BalanceState.Empty)
            return new WorkerResult(1, null, EmptyBalance, TimedOut: false, Cancelled: false, TimeSpan.Zero,
                ErrorTail: EmptyBalance);
        workingDirectory = RealPath.Resolve(workingDirectory);

        prompt = WorkerPrompts.ForRun(prompt, settings);
        var readOnly = WorkerPrompts.IsReadOnly(prompt);
        string[] writableDir = readOnly ? [] : ["--add-dir", workingDirectory];

        // A deepseek model is selected through a patch file; any other name means nothing to dsh. Effort is not supported.
        var model = settings?.Model ?? options.Model;
        var usePatch = model is not null && model.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase);
        var patchPath = usePatch ? Path.Combine(Path.GetTempPath(), $"capataz-worker-dsh-{Guid.NewGuid():N}.yml") : null;
        var price = model is not null && options.ModelPrices.TryGetValue(model, out var modelPrice) ? modelPrice : options.Price;
        var sandbox = OsSandbox.Policy(Sandbox) is { } policy
            ? policy with
            {
                ReadOnly = readOnly,
                // The patch file sits in the temporary folder, which the sandbox replaces.
                ReadablePaths = patchPath is null ? [] : [patchPath],
                KeepVariables =
                [
                    .. policy.KeepVariables,
                    string.IsNullOrWhiteSpace(options.ApiKeyVariable) ? ConfiguredKeyVariable : options.ApiKeyVariable.Trim(),
                ],
            }
            : null;

        try
        {
            string[] patchArgs = [];
            if (patchPath is not null)
            {
                await File.WriteAllTextAsync(patchPath, PatchYaml(model!), cancellationToken).ConfigureAwait(false);
                patchArgs = ["--patch", patchPath];
            }

            // The API key is inherited from the process environment; it is never logged or passed explicitly.
            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments =
                [
                    "--profile", "headless", .. patchArgs, "--json",
                    "--permission-mode", readOnly ? "read-only" : "workspace-write",
                    "--approval-policy", "never",
                    .. writableDir,
                    "-",
                ],
                WorkingDirectory = workingDirectory,
                StandardInput = WorkerPrompts.EnsureEditOnly(prompt),
                Environment = ProcessEnvironment(workingDirectory, options.ApiKeyVariable),
                Sandbox = sandbox,
            };

            return await RunCoreAsync(spec, price, readOnly, timeLimit, onProgress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (patchPath is not null)
            {
                try { File.Delete(patchPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static string PatchYaml(string model) =>
        "- id: agent-default-model\n  config:\n    provider: deepseek-official\n    model: " + model + "\n";

    private async Task<WorkerResult> RunCoreAsync(
        ProcessSpec spec,
        ModelPrice price,
        bool readOnly,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken)
    {
        var acc = new DshRunAccumulator(price);
        string? lastError = null;
        var stepLimitHit = false;
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line.Stream == OutputStream.StdOut)
                {
                    acc.Add(line.Text, _time.GetUtcNow());
                    if (!stepLimitHit && acc.Steps > options.MaxSteps)
                    {
                        stepLimitHit = true;
                        stepCts.Cancel();
                    }
                }
                else if (line.Text.StartsWith("dsh: ", StringComparison.Ordinal))
                {
                    lastError = line.Text;
                }
                return onProgress(line);
            },
            timeLimit,
            stepCts.Token).ConfigureAwait(false);

        var cancelled = result.Cancelled && !stepLimitHit || cancellationToken.IsCancellationRequested;
        var stepLimit = stepLimitHit && !cancellationToken.IsCancellationRequested;
        string? message = acc.FinalMessage;
        var errorText = acc.Error ?? lastError;
        if (stepLimit)
        {
            cancelled = false;
            // A read-only run delivers text, so what the model last said is kept.
            if (!readOnly)
                message = $"step limit {options.MaxSteps} reached";
        }
        else if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(message) && errorText is not null)
        {
            message = errorText;
        }

        return new WorkerResult(
            result.ExitCode,
            acc.Usage,
            message,
            result.TimedOut,
            cancelled,
            result.Duration,
            acc.EstimatedCostUsd,
            stepLimit,
            ErrorTail: !stepLimit && result.ExitCode != 0 ? errorText : null);
    }
}
