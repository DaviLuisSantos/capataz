using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core.Contracts;
using Capataz.Core.Privacy;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Workers;

/// <summary>
/// Coding worker backed by the Google Gemini <c>generateContent</c> REST API with function calling
/// (read/write/edit/list files and run commands inside the worktree).
/// </summary>
public sealed class GeminiWorker(
    IOptions<CapatazOptions> options,
    HttpClient? http = null,
    TimeProvider? time = null,
    Func<string, string?>? environment = null,
    IFreeQuotaTracker? freeQuota = null) : IWorker, IWorkerDefaults, IChatModelDefault, IResumableWorker
{
    private sealed record Conversation(List<object> Contents, string Model);
    private readonly KeptConversations<Conversation> _kept = new(time ?? TimeProvider.System);

    private const int MaxTurns = 25;

    /// <summary>Per-minute 429s of one model in a run before it is given up: the count kept here is only an estimate of Google's.</summary>
    private const int MaxShortLimits = 3;

    /// <summary>How long a model that did not answer is left out of every run.</summary>
    private const int HungModelCooldownSeconds = 90;

    private const int MaxCommandOutputChars = 12_000;
    private const int MaxFileReadChars = 24_000;
    public const int MaxListedFiles = 200;
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;

    public string Name => "gemini";

    public bool CanResume(WorkerSettings? settings) => settings is { KeepSession: true, ChatMode: false };

    public void ForgetSession(string sessionId) => _kept.Forget(sessionId);

    public string? DefaultModel
    {
        get
        {
            var o = options.Value.Gemini;
            var configured = WorkerValues.Clean(o.Model);
            if (!o.FreeTierOnly)
                return configured ?? "gemini-4-hydrogen";
            if (configured is not null && GeminiClient.IsAllowedFreeModel(configured, o.FreeModels))
                return configured;
            return o.FreeModels
                .Select(WorkerValues.Clean)
                .FirstOrDefault(m => m is not null && !m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase))
                ?? "gemini-4-hydrogen";
        }
    }
    public string? DefaultEffort => null;

    public string? DefaultChatModel
    {
        get
        {
            var o = options.Value.Gemini;
            var configured = WorkerValues.Clean(o.ChatModel);
            if (configured is null || (o.FreeTierOnly && !GeminiClient.IsAllowedFreeModel(configured, o.FreeModels)))
                return null;
            return configured;
        }
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var apiRequests = 0;
        var retries = 0;
        var lastRequestTurn = -1;
        var rateLimitHits = 0;
        var errors = 0;
        ApiCallMetrics Snapshot() => new(apiRequests, retries, rateLimitHits, errors);
        WorkerResult Fail(string reason, TimeSpan duration, long input = 0, long output = 0) =>
            new(1, Tokens(input, output), null, false, false, duration, ErrorTail: reason, FailureReason: reason,
                ApiCalls: Snapshot());

        var started = _time.GetTimestamp();
        var o = options.Value.Gemini;
        if (!o.Enabled)
            return Fail("gemini is not enabled", Elapsed(started));

        var varName = string.IsNullOrWhiteSpace(o.ApiKeyVariable) ? "GEMINI_API_KEY" : o.ApiKeyVariable.Trim();
        var apiKey = _env(varName)?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return Fail($"gemini API key not found in environment variable '{varName}'", Elapsed(started));

        var baseUrl = string.IsNullOrWhiteSpace(o.BaseUrl)
            ? "https://generativelanguage.googleapis.com/v1beta"
            : o.BaseUrl.Trim().TrimEnd('/');
        var requestedModel = WorkerValues.Clean(settings?.Model);
        if (requestedModel is not null && o.FreeTierOnly && !GeminiClient.IsAllowedFreeModel(requestedModel, o.FreeModels))
            return Fail($"gemini model '{requestedModel}' is blocked while Gemini:FreeTierOnly is enabled", Elapsed(started));

        var keep = CanResume(settings);
        var resume = keep ? WorkerValues.Clean(settings!.ResumeSession) : null;
        var rootDir = Path.GetFullPath(workingDirectory);
        Conversation? earlier = null;
        if (resume is not null && (earlier = _kept.Take(resume, rootDir)) is null)
            return new WorkerResult(1, null, null, false, false, Elapsed(started), SessionUnusable: true, ApiCalls: Snapshot());

        // A resumed conversation stays on the model that answered it.
        var primaryModel = earlier?.Model ?? requestedModel ?? (settings?.ChatMode == true ? DefaultChatModel : null)
            ?? DefaultModel ?? "gemini-4-hydrogen";
        if (o.FreeTierOnly && !GeminiClient.IsAllowedFreeModel(primaryModel, o.FreeModels))
            return Fail($"gemini model '{primaryModel}' is blocked while Gemini:FreeTierOnly is enabled", Elapsed(started));

        var modelCandidates = BuildCandidates(primaryModel, o).Where(DataScope.ModelFilter(Name)).ToList();
        if (modelCandidates.Count == 0)
            return Fail(DataScope.Refusal(Name, primaryModel) ?? $"gemini model '{primaryModel}' is not allowed", Elapsed(started));
        var modelIndex = 0;
        var shortLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var paced = o.FreeTierOnly && freeQuota is not null;
        var model = modelCandidates[0];
        var thinkingLevel = ThinkingLevel(settings?.Effort);
        var effectiveLimit = timeLimit > TimeSpan.Zero ? timeLimit : TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds));
        var callLimit = TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds));
        // A chat only reads: it gets the tools that change nothing and is told to answer, not to work on the folder.
        var chat = settings?.ChatMode == true || WorkerPrompts.IsReadOnly(prompt);
        var stream = settings?.StreamText == true;
        var commands = settings?.Commands;
        var tools = chat ? ReadOnlyToolDeclarations
            : commands is { Prefixes.Count: 0 } ? ToolDeclarations[..^1] // run_command is the last one
            : ToolDeclarations;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveLimit);
        var ct = timeoutCts.Token;

        var contents = earlier?.Contents ?? new List<object>
        {
            new
            {
                role = "user",
                parts = new object[]
                {
                    new
                    {
                        text = chat
                            ? $"Working directory: {rootDir}\n" +
                              "Answer the message directly. Use the tools only when the answer depends on a file of the " +
                              "working directory; you cannot change files or run commands.\n\n" +
                              prompt
                            : $"Working directory: {rootDir}\n" +
                              "Use the provided tools to inspect, edit, or create files and run commands as needed. " +
                              "Prefer read_files and edit_files (or parallel tool calls) when inspecting or editing multiple files to minimize API round-trips. " +
                              "When finished, reply with a concise summary of what you did.\n\n" +
                              prompt
                    }
                }
            }
        };
        if (earlier is not null)
            contents.Add(new { role = "user", parts = new object[] { new { text = prompt } } });

        long totalIn = 0;
        long totalOut = 0;
        string? finalMessage = null;
        // Why a model with quota left the rotation: with the others out for the day, this ended the run, not the account's quota.
        string? down = null;
        var freeLimits = new FreeLimits();
        // With no model left because of the job's own limits, another free route takes the work instead of the failure being reported.
        WorkerResult NoModelLeft(WorkerResult failure) =>
            freeLimits.Settle() is { } reason ? failure with { ErrorTail = reason, FailureReason = reason } : failure;

        try
        {
            // The second time the model is told; the third it is out.
            RequestFingerprint repeated = new(), repetitions = new(3);

            // The model that takes over from one that loops; null when no other can answer within a minute or so.
            string? NextAfterLoop()
            {
                var at = modelCandidates.IndexOf(model);
                return modelCandidates.Skip(at + 1).Concat(modelCandidates.Take(at)).FirstOrDefault(m => !paced
                    || freeQuota!.CanAccept("gemini", m, EstimateTokens(contents)) is var gate
                        && (gate.Allowed || FreeQuotaPacing.WaitOf(gate, _time) is not null));
            }

            for (var turn = 0; turn < MaxTurns; turn++)
            {
                ct.ThrowIfCancellationRequested();
                if (o.MaxApiRequestsPerRun > 0 && apiRequests >= o.MaxApiRequestsPerRun)
                    return new WorkerResult(0, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                        StepLimitHit: true, FailureReason: $"{WorkerFailures.MaxSteps}: gemini API request budget ({o.MaxApiRequestsPerRun}) reached",
                        ApiCalls: Snapshot());

                // The only place that changes model after a failure; false = no model left, and the caller ends the run.
                // With keep, the failed one stays in the rotation: it is only over its limit of the minute.
                async ValueTask<bool> TryNextModelAsync(string why, bool keep = false)
                {
                    if (modelCandidates.Count == 1 && !keep)
                        return false;
                    if (keep)
                        modelIndex++;
                    else
                        modelCandidates.RemoveAt(modelIndex);
                    modelIndex %= modelCandidates.Count;
                    var next = modelCandidates[modelIndex];
                    turn--; // the same turn is asked again, with the conversation as it is
                    await onProgress(new OutputLine(OutputStream.StdErr, $"gemini: {model} failed ({why}), trying {next}"))
                        .ConfigureAwait(false);
                    model = next;
                    return true;
                }

                if (paced)
                {
                    string? blocked = null;
                    TimeSpan? soonest = null;
                    var soonestIndex = 0;
                    var skipped = 0;
                    // The conversation stays on its model while it has room; the others take turns when it does not.
                    while (skipped < modelCandidates.Count
                        && freeQuota!.TryStart("gemini", modelCandidates[modelIndex], EstimateTokens(contents)) is { Allowed: false } gate)
                    {
                        var held = modelCandidates[modelIndex];
                        if (FreeQuotaPacing.WaitOf(gate, _time) is { } back && (soonest is null || back < soonest))
                            (soonest, soonestIndex) = (back, modelIndex);
                        // A gate that clears in a minute says more than a daily one: the worker is worth asking again soon.
                        if (blocked is null || gate.Reason?.Contains("daily", StringComparison.OrdinalIgnoreCase) == false)
                            blocked = gate.Reason;
                        modelIndex = (modelIndex + 1) % modelCandidates.Count;
                        skipped++;
                        // Said in the log: without it the next line would be about a model nobody saw being chosen.
                        await onProgress(new OutputLine(OutputStream.StdErr,
                            $"gemini: {held} skipped ({gate.Reason ?? "free quota"})" +
                            (skipped < modelCandidates.Count ? $", trying {modelCandidates[modelIndex]}" : "")))
                            .ConfigureAwait(false);
                    }
                    if (skipped >= modelCandidates.Count && soonest is { } wait && _time.GetElapsedTime(started) + wait < effectiveLimit)
                    {
                        modelIndex = soonestIndex;
                        await onProgress(new OutputLine(OutputStream.StdErr,
                            $"gemini: waiting {Math.Ceiling(wait.TotalSeconds):F0}s for the per-minute limit of {modelCandidates[modelIndex]}"))
                            .ConfigureAwait(false);
                        await Task.Delay(wait, _time, ct).ConfigureAwait(false);
                        turn--;
                        continue;
                    }
                    if (skipped >= modelCandidates.Count && down is not null
                        && blocked?.Contains("daily", StringComparison.OrdinalIgnoreCase) == true)
                        return NoModelLeft(Fail(down, Elapsed(started), totalIn, totalOut));
                    if (skipped >= modelCandidates.Count)
                        return NoModelLeft(Fail($"gemini free quota exhausted across all free models: {blocked ?? "no model left"}",
                            Elapsed(started), totalIn, totalOut));
                    model = modelCandidates[modelIndex];
                }

                var payload = new Dictionary<string, object?>
                {
                    ["contents"] = contents,
                    ["tools"] = new[] { new { functionDeclarations = tools } }
                };
                if (thinkingLevel is not null)
                    payload["generationConfig"] = new { thinkingConfig = new { thinkingLevel } };

                var method = stream ? "streamGenerateContent?alt=sse&key=" : "generateContent?key=";
                var url = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:{method}{Uri.EscapeDataString(apiKey)}";
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };

                // Each call has its own limit: a model that hangs would otherwise hold the run for all of its time.
                HttpResponseMessage? answer = null;
                string body;
                string? unreachable = null;
                FreeLimit? capped = null;
                var why = "";
                using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    // A streamed call answers as soon as the model starts: with another model to try, a slow start is not waited out.
                    var canFallBack = modelCandidates.Count > 1;
                    var firstAnswer = o.FirstAnswerSeconds > 0 ? TimeSpan.FromSeconds(o.FirstAnswerSeconds) : callLimit;
                    var firstLimit = stream && canFallBack && firstAnswer < callLimit ? firstAnswer : callLimit;
                    var waited = firstLimit;
                    callCts.CancelAfter(firstLimit);
                    void Sent()
                    {
                        if (lastRequestTurn == turn)
                            retries++;
                        lastRequestTurn = turn;
                        apiRequests++;
                    }
                    try
                    {
                        answer = await FreeCallContext.SendAsync(_http, req,
                            stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                            callCts.Token, "gemini", model, freeQuota, o.FreeTierOnly, Sent).ConfigureAwait(false);
                        if (answer.StatusCode == HttpStatusCode.TooManyRequests)
                            rateLimitHits++;
                        waited = callLimit;
                        callCts.CancelAfter(callLimit);
                        body = stream && answer.IsSuccessStatusCode
                            ? await ReadStreamAsync(answer, onProgress, callCts.Token).ConfigureAwait(false)
                            : await answer.Content.ReadAsStringAsync(callCts.Token).ConfigureAwait(false);
                    }
                    catch (FreeCallContext.Refused refused) when (refused.Limit is not null)
                    {
                        body = "";
                        capped = refused.Limit;
                    }
                    catch (FreeCallContext.Refused)
                    {
                        return Fail("Free quota reservation refused before sending", Elapsed(started), totalIn, totalOut);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested || FreeCallContext.Current?.Paused == true)
                    {
                        answer?.Dispose();
                        if (paced && FreeCallContext.Current?.Paused != true)
                            freeQuota!.RecordAttempt("gemini", model, 0, false, false);
                        if (!cancellationToken.IsCancellationRequested || answer is { IsSuccessStatusCode: false })
                            errors++;
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        body = "";
                        unreachable = $"Gemini API timed out after {waited.TotalSeconds:F0}s ({model})";
                        why = $"timed out after {waited.TotalSeconds:F0}s";
                        // Sent, so it counts; and the runs in parallel leave the model alone instead of losing the same wait.
                        if (paced)
                            freeQuota!.RecordAttempt("gemini", model, 0, rateLimited: false, dailyExhausted: false,
                                cooldownSeconds: HungModelCooldownSeconds);
                    }
                    // A connection that drops while the body is read is an IOException; a bad streamed line, a JsonException.
                    catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
                    {
                        body = "";
                        if (paced)
                            freeQuota!.RecordAttempt("gemini", model, 0, false, false);
                        unreachable = $"Gemini worker error: {ex.Message}";
                        why = ex is JsonException ? "invalid body" : "network error";
                    }
                }
                using var resp = answer;

                if (capped is not null)
                {
                    freeLimits.Add(capped);
                    if (await TryNextModelAsync($"free calls of the job used up, {capped.Detail}").ConfigureAwait(false))
                        continue;
                    return NoModelLeft(Fail($"gemini free quota of the job reached: {capped.Detail}", Elapsed(started), totalIn, totalOut));
                }

                if (unreachable is not null || resp is null)
                {
                    errors++;
                    down = unreachable ?? down;
                    if (await TryNextModelAsync(why).ConfigureAwait(false))
                        continue;
                    return NoModelLeft(new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                        ErrorTail: unreachable, FailureReason: unreachable, ApiCalls: Snapshot()));
                }

                if (!resp.IsSuccessStatusCode)
                {
                    errors++;
                    var status = (int)resp.StatusCode;
                    var daily = false;
                    if (status == 429)
                    {
                        daily = GeminiClient.IsDailyQuotaError(body, body);
                        var seconds = GeminiClient.RetrySeconds(resp, body, _time.GetUtcNow());
                        freeQuota?.RecordAttempt("gemini", model, 0, rateLimited: true, dailyExhausted: daily,
                            cooldownSeconds: daily ? null : seconds);
                        if (o.FreeTierOnly)
                            freeLimits.AddRateLimit("gemini", model, daily && freeQuota is not null
                                ? freeQuota.GetSnapshot("gemini", model).ResetsAt : _time.GetUtcNow().AddSeconds(seconds));
                    }
                    else if (status == 503)
                    {
                        freeQuota?.RecordAttempt("gemini", model, 0, rateLimited: false, dailyExhausted: false,
                            cooldownSeconds: GeminiClient.OverloadedCooldownSeconds);
                    }
                    // Each try spends one of the few calls of a job that limits them: there the model is not asked again in this run.
                    var overTheMinute = paced && FreeCallContext.Current?.Enforcing != true && status == 429 && !daily && !GeminiClient.SaysAccountMoney(body)
                        && (shortLimits[model] = shortLimits.GetValueOrDefault(model) + 1) < MaxShortLimits;
                    if (status >= 500)
                        down = $"Gemini API HTTP {status} ({resp.StatusCode}): {Truncate(body, 500)}";
                    if (Rotates(status) && await TryNextModelAsync($"HTTP {status}", keep: overTheMinute).ConfigureAwait(false))
                        continue;
                    var hint = status == 429 && !daily && !WorkerFailures.SaysShortLimit(body) && !GeminiClient.SaysAccountMoney(body)
                        ? " (per minute rate limit)"
                        : "";
                    var err = $"Gemini API HTTP {status} ({resp.StatusCode}){hint}: {Truncate(body, 500)}";
                    var failed = new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                        ErrorTail: err, FailureReason: err, ApiCalls: Snapshot());
                    return Rotates(status) ? NoModelLeft(failed) : failed;
                }

                JsonDocument parsed;
                try
                {
                    parsed = JsonDocument.Parse(body);
                }
                catch (JsonException ex)
                {
                    errors++;
                    if (await TryNextModelAsync("invalid body").ConfigureAwait(false))
                        continue;
                    var err = $"Gemini worker error: {ex.Message}";
                    return NoModelLeft(new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                        ErrorTail: err, FailureReason: err, ApiCalls: Snapshot()));
                }
                using var doc = parsed;
                var root = doc.RootElement;
                var isObject = root.ValueKind == JsonValueKind.Object;

                long turnIn = 0;
                if (isObject && root.TryGetProperty("usageMetadata", out var usage))
                {
                    if (usage.TryGetProperty("promptTokenCount", out var pt) && pt.TryGetInt64(out var pVal))
                    {
                        turnIn = pVal;
                        totalIn += pVal;
                    }
                    if (usage.TryGetProperty("candidatesTokenCount", out var ctEl) && ctEl.TryGetInt64(out var cVal))
                        totalOut += cVal;
                }
                if (o.FreeTierOnly)
                    freeQuota?.RecordAttempt("gemini", model, turnIn, rateLimited: false, dailyExhausted: false);

                if (!isObject || !root.TryGetProperty("candidates", out var candidates)
                    || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
                {
                    errors++;
                    if (await TryNextModelAsync("no candidates").ConfigureAwait(false))
                        continue;
                    return NoModelLeft(Fail("Gemini returned no candidates.", Elapsed(started), totalIn, totalOut));
                }

                var candidate = candidates[0];
                if (candidate.ValueKind != JsonValueKind.Object || !candidate.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.Object || !content.TryGetProperty("parts", out var parts)
                    || parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0)
                {
                    errors++;
                    if (await TryNextModelAsync("no content parts").ConfigureAwait(false))
                        continue;
                    return NoModelLeft(Fail("Gemini candidate had no content parts.", Elapsed(started), totalIn, totalOut));
                }

                var modelParts = new List<object>();
                var functionCalls = new List<(string Name, JsonElement Args)>();
                var textBuilder = new StringBuilder();

                foreach (var part in parts.EnumerateArray())
                {
                    var isThought = part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True;
                    JsonElement sig = default;
                    var hasSig = part.TryGetProperty("thoughtSignature", out sig) && sig.ValueKind != JsonValueKind.Null
                                 && sig.ValueKind != JsonValueKind.Undefined;
                    if (hasSig) sig = sig.Clone();

                    if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    {
                        var s = txt.GetString();
                        if (!string.IsNullOrEmpty(s))
                        {
                            if (!isThought) textBuilder.Append(s);
                            var p = new Dictionary<string, object> { ["text"] = s };
                            if (isThought) p["thought"] = true;
                            if (hasSig) p["thoughtSignature"] = sig;
                            modelParts.Add(p);
                        }
                    }
                    else if (part.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
                    {
                        var fnName = fc.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        var fnArgs = fc.TryGetProperty("args", out var a) ? a.Clone() : default;
                        functionCalls.Add((fnName, fnArgs));
                        var p = new Dictionary<string, object> { ["functionCall"] = new { name = fnName, args = fnArgs } };
                        if (hasSig) p["thoughtSignature"] = sig;
                        modelParts.Add(p);
                    }
                }

                if (textBuilder.Length > 0)
                    finalMessage = textBuilder.ToString();

                if (functionCalls.Count == 0)
                {
                    string? sessionId = null;
                    if (keep)
                    {
                        if (modelParts.Count == 0) modelParts.Add(new { text = "Done." });
                        contents.Add(new { role = "model", parts = modelParts });
                        sessionId = resume ?? Guid.NewGuid().ToString("N");
                        _kept.Keep(sessionId, rootDir, new Conversation(contents, model));
                    }
                    return new WorkerResult(0, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                        SessionId: sessionId, ApiCalls: Snapshot());
                }

                contents.Add(new { role = "model", parts = modelParts });

                var responseParts = new List<object>();
                var callIndex = 0;
                var switched = false;
                void Respond(string name, string result) =>
                    responseParts.Add(new { functionResponse = new { name, response = new { result } } });
                foreach (var (fnName, fnArgs) in functionCalls)
                {
                    if (switched)
                    {
                        Respond(fnName, LoopSwitch.NotRun);
                        continue;
                    }
                    var callId = $"g{turn}-{callIndex++}";
                    await onProgress(new OutputLine(OutputStream.StdOut, ProgressLine(fnName, fnArgs, callId))).ConfigureAwait(false);
                    var result = chat && fnName is not ("read_file" or "read_files" or "list_files")
                        ? "error: this conversation is read-only; files cannot be changed and commands cannot be run"
                        : await ExecuteToolAsync(rootDir, fnName, fnArgs, commands, ct).ConfigureAwait(false);
                    var changed = fnName switch
                    {
                        "write_file" => result.StartsWith("Wrote ", StringComparison.Ordinal),
                        "edit_file" => result.StartsWith("Edited ", StringComparison.Ordinal),
                        "edit_files" => result.Contains("\": Edited ", StringComparison.Ordinal),
                        _ => false,
                    };
                    var ended = new OutputLine(OutputStream.StdOut, EndLine(callId, result, changed));
                    var (told, looped) = (false, false);
                    if (FreeCallContext.Current?.Enforcing != false && !changed)
                    {
                        var input = WorkerActivityParser.Fingerprint(fnArgs) ?? "";
                        told = repeated.Observe(fnName, result, input);
                        looped = repetitions.Observe(fnName, result, input);
                    }
                    else
                    {
                        (repeated, repetitions) = (new(), new(3));
                    }
                    var next = looped ? NextAfterLoop() : null;
                    if (next is not null)
                        await onProgress(LoopSwitch.Line(model)).ConfigureAwait(false);
                    await onProgress(ended).ConfigureAwait(false);
                    if (next is not null)
                    {
                        await onProgress(new OutputLine(OutputStream.StdErr, $"gemini: {model} kept repeating the same calls, trying {next}"))
                            .ConfigureAwait(false);
                        modelCandidates.Remove(model);
                        modelIndex = modelCandidates.IndexOf(next);
                        model = next;
                        (repeated, repetitions, switched) = (new(), new(3), true);
                        result += "\n" + LoopSwitch.Notice;
                    }
                    else if (looped)
                    {
                        const string reason = "stuck_loop: Gemini repeated identical tool results without progress.";
                        return new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                            LoopDetected: true, ApiCalls: Snapshot(), FailureReason: reason);
                    }
                    else if (told)
                    {
                        result += "\n" + LoopSwitch.Warning;
                    }
                    Respond(fnName, result);
                }

                contents.Add(new { role = "user", parts = responseParts });
            }

            // No FailureReason: that marks a run whose changes are discarded. At the turn limit they are kept and
            // verification decides.
            return new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                StepLimitHit: true, ApiCalls: Snapshot());
        }
        catch (FreeCallContext.Refused)
        {
            return new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, TimedOut: false, Cancelled: true, Elapsed(started),
                ApiCalls: Snapshot());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, TimedOut: true, Cancelled: false, Elapsed(started),
                FailureReason: $"Gemini timed out after {effectiveLimit.TotalSeconds:F0}s.", ApiCalls: Snapshot());
        }
        catch (OperationCanceledException)
        {
            return new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, TimedOut: false, Cancelled: true, Elapsed(started),
                ApiCalls: Snapshot());
        }
        catch (Exception ex)
        {
            var err = $"Gemini worker error: {ex.Message}";
            return new WorkerResult(1, Tokens(totalIn, totalOut), finalMessage, false, false, Elapsed(started),
                ErrorTail: err, FailureReason: err, ApiCalls: Snapshot());
        }
    }

    /// <summary>
    /// Reads a <c>streamGenerateContent</c> answer (SSE), reporting each piece of text as it arrives, and returns it in the
    /// shape of a <c>generateContent</c> body: all parts in one candidate, with the last usage.
    /// </summary>
    public static async Task<string> ReadStreamAsync(
        HttpResponseMessage response, Func<OutputLine, ValueTask> onProgress, CancellationToken ct)
    {
        var parts = new List<JsonElement>();
        JsonElement? usage = null;
        using var streamBody = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(streamBody, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var json = line.AsSpan(5).Trim().ToString();
            if (json.Length == 0 || json[0] != '{')
                continue;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _))
                return json;
            if (root.TryGetProperty("usageMetadata", out var u))
                usage = u.Clone();
            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array
                || candidates.GetArrayLength() == 0
                || !candidates[0].TryGetProperty("content", out var content)
                || !content.TryGetProperty("parts", out var chunkParts) || chunkParts.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var part in chunkParts.EnumerateArray())
            {
                parts.Add(part.Clone());
                var isThought = part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True;
                if (!isThought && part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String
                    && txt.GetString() is { Length: > 0 } text)
                    await onProgress(new OutputLine(OutputStream.StdOut,
                        JsonSerializer.Serialize(new { type = "text", text }))).ConfigureAwait(false);
            }
        }

        var body = new Dictionary<string, object?>();
        if (usage is not null) body["usageMetadata"] = usage;
        if (parts.Count > 0)
            body["candidates"] = new[] { new { content = new { role = "model", parts } } };
        return JsonSerializer.Serialize(body);
    }

    /// <summary>The models to try, in order: the primary one and then the rotation, each once.</summary>
    internal static List<string> BuildCandidates(string primary, GeminiOptions o)
    {
        var list = new List<string> { primary };
        if (!o.ModelRotation)
            return list;

        var explicitList = o.RotationModels is { Count: > 0 };
        var seen = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        foreach (var raw in explicitList ? o.RotationModels : o.FreeModels ?? [])
        {
            var m = WorkerValues.Clean(raw);
            if (m is null || (!explicitList && m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (o.FreeTierOnly && !GeminiClient.IsAllowedFreeModel(m, o.FreeModels))
                continue;
            if (seen.Add(m))
                list.Add(m);
        }
        return list;
    }

    /// <summary>What the conversation will cost of the tokens of the minute, at about four characters a token.</summary>
    private static long EstimateTokens(List<object> contents) => JsonSerializer.SerializeToUtf8Bytes(contents).LongLength / 4;

    /// <summary>False for a failure of the account or of the request, which another model would repeat.</summary>
    internal static bool Rotates(int status) => status is not (400 or 401 or 403);

    /// <summary>Maps the router effort to a Gemini thinking level (minimal/low/medium/high); null leaves the model default.</summary>
    internal static string? ThinkingLevel(string? effort) =>
        WorkerValues.Clean(effort)?.ToLowerInvariant() switch
        {
            "none" or "minimal" => "minimal",
            "low" => "low",
            "medium" => "medium",
            "high" or "xhigh" or "max" => "high",
            _ => null
        };

    /// <summary>
    /// The progress line of one tool call, as a <c>tool_call</c> JSON line that <see cref="WorkerActivityParser"/> turns
    /// into a <see cref="WorkerActivity"/>: the stuck detector then compares the whole input (via <c>digest</c>), so three
    /// different edits of one file, or three reads of different lines, are progress and not a loop. Large texts
    /// (file contents, edit texts) stay out of the line; only their hash goes in.
    /// </summary>
    public static string ProgressLine(string tool, JsonElement args, string? callId = null)
    {
        var path = Str(args, "path");
        var isDirectory = tool == "list_files";
        return JsonSerializer.Serialize(new
        {
            type = "tool_call",
            awaitResult = callId is not null,
            callId,
            tool,
            input = new
            {
                file_path = isDirectory ? null : path,
                path = isDirectory ? path : null,
                pattern = Str(args, "pattern"),
                command = Str(args, "command"),
                start_line = Int(args, "start_line"),
                end_line = Int(args, "end_line"),
                digest = WorkerActivityParser.Fingerprint(args),
            },
        });
    }

    /// <summary>
    /// The end of one tool call as a synthetic <c>tool_call_update</c> line with the observed edit effect.
    /// The tools answer with plain text, so a failure is read from the text: the
    /// <c>exit=N</c> head of a command, or one of the tool's own error messages.
    /// </summary>
    public static string EndLine(string callId, string result, bool changed = false)
    {
        int? exitCode = null;
        string? error = null;
        if (result.StartsWith("exit=", StringComparison.Ordinal))
        {
            var end = result.IndexOf('\n');
            var head = end < 0 ? result[5..] : result[5..end];
            if (int.TryParse(head.Trim(), out var code))
            {
                exitCode = code;
                if (code != 0) error = $"exit {code}";
            }
        }
        else if (result.StartsWith("Tool error:", StringComparison.Ordinal)
                 || result.StartsWith("error:", StringComparison.OrdinalIgnoreCase)
                 || result.StartsWith("old_text not found", StringComparison.Ordinal)
                 || result.StartsWith("Unknown tool", StringComparison.Ordinal)
                 || result.StartsWith("File not found", StringComparison.Ordinal)
                 || result.StartsWith("Failed to start", StringComparison.Ordinal)
                 || result.StartsWith("command not allowed", StringComparison.Ordinal)
                 || result == "command is required.")
        {
            var line = result.Split('\n', 2)[0].Trim();
            error = line.Length <= 160 ? line : line[..160];
        }
        return JsonSerializer.Serialize(new
        {
            type = "tool_call_update",
            changed,
            resultDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(result)))[..16],
            callId,
            status = error is null ? "completed" : "failed",
            exitCode,
            error,
        });
    }

    private static async Task<string> ExecuteToolAsync(string rootDir, string name, JsonElement args, CommandPolicy? commands, CancellationToken ct)
    {
        try
        {
            return name switch
            {
                "read_file" => ReadFileTool(rootDir, args),
                "read_files" => BatchTool(rootDir, args, false, ct),
                "edit_files" => BatchTool(rootDir, args, true, ct),
                "write_file" => WriteFileTool(rootDir, args),
                "edit_file" => EditFileTool(rootDir, args),
                "list_files" => ListFilesTool(rootDir, args),
                "run_command" => await RunCommandToolAsync(rootDir, args, commands, ct).ConfigureAwait(false),
                _ => $"Unknown tool '{name}'."
            };
        }
        catch (Exception ex)
        {
            return $"Tool error: {ex.Message}";
        }
    }

    private static string BatchTool(string rootDir, JsonElement args, bool editing, CancellationToken ct)
    {
        var field = editing ? "edits" : "files";
        var limit = editing ? 20 : 10;
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(field, out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() < 1 || items.GetArrayLength() > limit)
            return $"Tool error: {field} must be an array of 1 to {limit} items.";

        var output = new StringBuilder();
        foreach (var item in items.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var path = Str(item, "path");
            if (output.Length > 0)
                output.AppendLine();
            output.Append(JsonSerializer.Serialize(path)).Append(": ");
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    output.Append("Tool error: path is required.");
                else if (editing && string.IsNullOrEmpty(Str(item, "old_text")))
                    output.Append("Tool error: old_text is required.");
                else if (editing && Str(item, "new_text") is null)
                    output.Append("Tool error: new_text is required.");
                else
                    output.Append(editing ? EditFileTool(rootDir, item) : ReadFileTool(rootDir, item));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                output.Append("Tool error: ").Append(ex.Message);
            }
            const int maxOutput = MaxFileReadChars * 2;
            if (!editing && output.Length > maxOutput)
            {
                output.Length = maxOutput - 3;
                if (char.IsHighSurrogate(output[output.Length - 1]))
                    output.Length--;
                output.Append("...");
                break;
            }
        }
        return output.ToString();
    }

    internal static string ResolveInside(string rootDir, string? relPath)
    {
        var candidate = string.IsNullOrWhiteSpace(relPath) ? rootDir : Path.GetFullPath(Path.Combine(rootDir, relPath));
        var normalizedRoot = rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar;
        if (!string.Equals(candidate, rootDir, StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path '{relPath}' is outside the working directory.");
        }
        return candidate;
    }

    private static string ReadFileTool(string rootDir, JsonElement args)
    {
        var path = ResolveInside(rootDir, Str(args, "path"));
        if (!File.Exists(path))
            return $"File not found: {path}";
        var lines = File.ReadAllLines(path);
        var start = Int(args, "start_line") ?? 1;
        var end = Int(args, "end_line") ?? lines.Length;
        start = Math.Max(1, start);
        end = Math.Min(lines.Length, Math.Max(start, end));
        var sb = new StringBuilder();
        for (var i = start; i <= end; i++)
        {
            sb.Append(i).Append(": ").AppendLine(lines[i - 1]);
            if (sb.Length >= MaxFileReadChars)
            {
                sb.AppendLine("... (truncated)");
                break;
            }
        }
        return sb.ToString();
    }

    private static string WriteFileTool(string rootDir, JsonElement args)
    {
        var path = ResolveInside(rootDir, Str(args, "path"));
        var content = Str(args, "content") ?? "";
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        // Text refuses a file in another encoding, which would lose its accents.
        if (File.Exists(path) && FreeHttpTools.Text(path) == content)
            return "No change: file already contains this text.";
        File.WriteAllText(path, content, FreeHttpTools.EncodingOf(path));
        return $"Wrote {content.Length} chars to {Path.GetRelativePath(rootDir, path)}.";
    }

    private static string EditFileTool(string rootDir, JsonElement args)
    {
        var path = ResolveInside(rootDir, Str(args, "path"));
        if (!File.Exists(path))
            return $"File not found: {path}";
        var oldText = Str(args, "old_text") ?? "";
        var newText = Str(args, "new_text") ?? "";
        var text = FreeHttpTools.Text(path);
        var idx = text.IndexOf(oldText, StringComparison.Ordinal);
        if (idx < 0)
            return "old_text not found in file.";
        var updated = string.Concat(text.AsSpan(0, idx), newText, text.AsSpan(idx + oldText.Length));
        if (text == updated) return "No change: identical replacement.";
        File.WriteAllText(path, updated, FreeHttpTools.EncodingOf(path));
        return $"Edited {Path.GetRelativePath(rootDir, path)}.";
    }

    public static string ListFilesTool(string rootDir, JsonElement args)
    {
        var dir = ResolveInside(rootDir, Str(args, "path"));
        if (!Directory.Exists(dir))
            return $"Directory not found: {dir}";
        var pattern = Str(args, "pattern") ?? "*";
        var files = Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(rootDir, f))
            .Where(f => !IsIgnoredPath(f))
            .Take(MaxListedFiles + 1)
            .ToList();
        if (files.Count <= MaxListedFiles)
            return files.Count == 0 ? "No files found." : string.Join('\n', files);
        // Say that the list was cut, so the model narrows the search instead of trying the same listing again.
        return string.Join('\n', files.Take(MaxListedFiles))
               + $"\n... (truncated: more than {MaxListedFiles} files; list a subdirectory or pass a pattern to see the rest)";
    }

    private static readonly string[] IgnoredDirectories = [".git", "bin", "obj", "node_modules"];

    /// <summary>Build output, dependencies and git internals: noise that would push the real files out of the list.</summary>
    internal static bool IsIgnoredPath(string relativePath) =>
        relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .SkipLast(1)
            .Any(segment => IgnoredDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase));

    private static async Task<string> RunCommandToolAsync(string rootDir, JsonElement args, CommandPolicy? commands, CancellationToken ct)
    {
        var command = Str(args, "command");
        if (string.IsNullOrWhiteSpace(command))
            return "command is required.";
        if (commands?.Allows(command) == false)
            return commands.Refusal;

        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "pwsh" : "sh",
            WorkingDirectory = rootDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (isWindows)
        {
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        WorkerEnvironment.Apply(psi, WorkerEnvironment.Overrides(workingDirectory: rootDir));
        Processes.FolderEnvironment.Apply(psi);

        using var proc = Process.Start(psi);
        if (proc is null)
            return "Failed to start process.";

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        var combined = $"exit={proc.ExitCode}\n{stdout}";
        if (!string.IsNullOrWhiteSpace(stderr))
            combined += $"\n[stderr]\n{stderr}";
        return Truncate(combined, MaxCommandOutputChars);
    }

    private static string? Str(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? Int(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.TryGetInt32(out var i)
            ? i
            : null;

    private TimeSpan Elapsed(long started) => _time.GetElapsedTime(started);

    private static TokenUsage? Tokens(long input, long output) =>
        input == 0 && output == 0 ? null : new TokenUsage(input, 0, 0, output, 0);

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";

    private static object[] ReadOnlyToolDeclarations => [ReadDeclaration, ToolDeclarations[3], ReadBatch];

    private static readonly object ReadParameters = new
    {
        type = "object",
        properties = new
        {
            path = new { type = "string", description = "Relative path to the file." },
            start_line = new { type = "integer", description = "Optional 1-based start line." },
            end_line = new { type = "integer", description = "Optional 1-based end line." }
        },
        required = new[] { "path" }
    };

    private static readonly object EditParameters = new
    {
        type = "object",
        properties = new
        {
            path = new { type = "string", description = "Relative path to the file." },
            old_text = new { type = "string", description = "Exact text to replace." },
            new_text = new { type = "string", description = "Replacement text." }
        },
        required = new[] { "path", "old_text", "new_text" }
    };

    private static readonly object ReadBatch = new
    {
        name = "read_files",
        description = "Read up to 10 files (48,000 characters combined).",
        parameters = new
        {
            type = "object",
            properties = new { files = new { type = "array", items = ReadParameters } },
            required = new[] { "files" }
        }
    };

    private static readonly object ReadDeclaration = new
    {
        name = "read_file",
        description = "Read a file inside the working directory.",
        parameters = ReadParameters
    };

    private static readonly object[] ToolDeclarations =
    [
        ReadDeclaration,
        new
        {
            name = "write_file",
            description = "Create or overwrite a file inside the working directory.",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Relative path to the file." },
                    content = new { type = "string", description = "Full file contents." }
                },
                required = new[] { "path", "content" }
            }
        },
        new
        {
            name = "edit_file",
            description = "Replace an exact substring in a file inside the working directory.",
            parameters = EditParameters
        },
        new
        {
            name = "list_files",
            description = "List files inside the working directory.",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Optional relative subdirectory." },
                    pattern = new { type = "string", description = "Optional glob pattern (default '*')." }
                }
            }
        },
        ReadBatch,
        new
        {
            name = "edit_files",
            description = "Apply up to 20 exact replacements in order, reporting each result.",
            parameters = new
            {
                type = "object",
                properties = new { edits = new { type = "array", items = EditParameters } },
                required = new[] { "edits" }
            }
        },
        new
        {
            name = "run_command",
            description = "Run a shell command inside the working directory.",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    command = new { type = "string", description = "Command to execute." }
                },
                required = new[] { "command" }
            }
        }
    ];
}
