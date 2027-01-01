using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core.Contracts;
using Capataz.Core.Privacy;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>A model of <see cref="FreeHttpOptions.Models"/> and where it answers.</summary>
internal sealed record FreeHttpRoute(string Provider, string Model, string Endpoint, string ApiKey, int? MaxContextTokens)
{
    public string Id => $"{Provider}/{Model}";
}

/// <summary>
/// Coding worker that calls the <c>chat/completions</c> API of the free providers itself, with function calling, and runs the
/// tools inside the worktree. No CLI in the middle: a model that is limited, silent or gone gives its turn to the next one, with
/// the conversation as it is, and every call is counted.
/// </summary>
public sealed class FreeHttpWorker(
    CapatazOptions options, TimeProvider time, IFreeQuotaTracker quota, IModelQuarantine quarantine,
    Func<string, string?>? environment = null, HttpClient? http = null) : IWorker, IWorkerDefaults, IResumableWorker
{
    public const string WorkerName = "free-http";
    private const string OpenRouter = "openrouter";

    /// <summary>Failures of one model in a run before it is given up.</summary>
    private const int MaxFailures = 3;

    /// <summary>A check slower than this is not repeated after each edit: the model still has the tool.</summary>
    private static readonly TimeSpan SlowCheck = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MissingModel = TimeSpan.FromHours(24);

    private sealed record Conversation(List<JsonObject> Messages, string RouteId);
    private sealed record ToolCall(string Id, string Name, string Arguments);
    private sealed record Turn(string Text, IReadOnlyList<ToolCall> Calls, long Input, long Output, bool Cut);

    /// <param name="Reason">What went wrong, for the log and the result.</param>
    /// <param name="Drop">The model is not worth another call in this run.</param>
    /// <param name="Provider">Nor is any other of its provider: the key or the account was refused.</param>
    /// <param name="Unsent">The job's own cap refused the call: nothing was asked of the provider.</param>
    private sealed record Failure(string Reason, bool Drop = false, bool Provider = false, bool Unsent = false);

    private readonly CapatazOptions _all = options;
    private readonly TimeProvider _time = time;
    private readonly IFreeQuotaTracker _quota = quota;
    private readonly IModelQuarantine _quarantine = quarantine;
    private readonly Func<string, string?> _env = environment ?? Environment.GetEnvironmentVariable;
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly KeptConversations<Conversation> _kept = new(time);

    public string Name => WorkerName;
    public string? DefaultModel => _all.FreeHttp.Models.Select(WorkerValues.Clean).FirstOrDefault(m => m is not null);
    public string? DefaultEffort => null;

    public bool CanResume(WorkerSettings? settings) => settings is { KeepSession: true, ChatMode: false };

    public void ForgetSession(string sessionId) => _kept.Forget(sessionId);

    /// <summary>The configured models that can be called now, in order: provider enabled, key present, free.</summary>
    internal static IReadOnlyList<FreeHttpRoute> Routes(CapatazOptions options, Func<string, string?> environment, string? first = null)
    {
        var routes = new List<FreeHttpRoute>();
        foreach (var id in options.FreeHttp.Models.Prepend(first ?? "").Select(WorkerValues.Clean).OfType<string>()
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var cut = id.IndexOf('/');
            if (cut <= 0 || cut == id.Length - 1)
                continue;
            var (provider, model) = (id[..cut].ToLowerInvariant(), id[(cut + 1)..]);
            if (provider == OpenRouter)
            {
                var o = options.OpenRouter;
                var url = WorkerValues.Clean(o.BaseUrl)?.TrimEnd('/') ?? "https://openrouter.ai/api/v1";
                if (o.Enabled && OpenRouterLimits.IsFreeModel(model) && Key(o.ApiKeyVariable ?? "OPENROUTER_API_KEY") is { } key)
                    routes.Add(new FreeHttpRoute(OpenRouter, model, $"{url}/chat/completions", key, null));
            }
            else if (options.CompatibleProvider(provider) is { } p && WorkerValues.Clean(p.BaseUrl) is { } url && Key(p.ApiKeyVariable) is { } key)
            {
                routes.Add(new FreeHttpRoute(provider, model, $"{url.TrimEnd('/')}/chat/completions", key, p.MaxContextTokens));
            }
        }
        return routes;

        string? Key(string? variable) => WorkerValues.Clean(variable) is { } name ? WorkerValues.Clean(environment(name)) : null;
    }

    /// <summary>The family of a <c>provider/model</c> name; null when it is not known.</summary>
    internal static string? FamilyOf(string? id) =>
        WorkerValues.Clean(id) is { } name
            ? ModelFamilies.FromModel(name.StartsWith(OpenRouter + "/", StringComparison.OrdinalIgnoreCase) ? name : name[(name.IndexOf('/') + 1)..])
            : null;

    public async Task<WorkerResult> RunAsync(
        string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken, WorkerSettings? settings = null)
    {
        var run = new Run(this, Path.GetFullPath(workingDirectory), onProgress, settings, WorkerPrompts.IsReadOnly(prompt));
        var limit = timeLimit > TimeSpan.Zero ? timeLimit : TimeSpan.FromSeconds(Math.Max(1, _all.FreeHttp.TimeoutSeconds));
        using var clock = new CancellationTokenSource(limit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, clock.Token);
        try
        {
            return await run.ExecuteAsync(prompt, limit, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && clock.IsCancellationRequested)
        {
            return run.End(1, $"free-http timed out after {limit.TotalSeconds:F0}s.") with { TimedOut = true };
        }
        catch (OperationCanceledException)
        {
            return run.End(1) with { Cancelled = true };
        }
        catch (Exception ex)
        {
            return run.End(1, $"free-http worker error: {ex.Message}");
        }
    }

    /// <summary>One run: the conversation, the models left and what was counted.</summary>
    private sealed class Run(
        FreeHttpWorker worker, string root, Func<OutputLine, ValueTask> onProgress, WorkerSettings? settings, bool readOnlyPrompt)
    {
        private readonly FreeHttpOptions _options = worker._all.FreeHttp;
        private readonly long _started = worker._time.GetTimestamp();
        private readonly bool _readOnly = readOnlyPrompt || settings?.ChatMode == true;
        private readonly Dictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);
        private List<FreeHttpRoute> _routes = [];
        private List<JsonObject> _messages = [];
        private int _at;
        private int _requests, _retries, _rateLimits, _errors, _stalls;
        private long _input, _output;
        private string? _finalMessage, _lastError;
        private readonly FreeLimits _limits = new();
        private bool _checksAreSlow, _compiles = true, _askedToFix;

        public WorkerResult End(int exitCode, string? failure = null) => new(
            exitCode, _input == 0 && _output == 0 ? null : new TokenUsage(_input, 0, 0, _output, 0), _finalMessage, false, false,
            worker._time.GetElapsedTime(_started), ErrorTail: failure, FailureReason: failure,
            ApiCalls: new ApiCallMetrics(_requests, _retries, _rateLimits, _errors, _stalls));

        public async Task<WorkerResult> ExecuteAsync(string prompt, TimeSpan limit, CancellationToken ct)
        {
            if (!_options.Enabled)
                return End(1, "free-http is not enabled");
            var keep = worker.CanResume(settings);
            var resume = keep ? WorkerValues.Clean(settings!.ResumeSession) : null;
            Conversation? earlier = null;
            if (resume is not null && (earlier = worker._kept.Take(resume, root)) is null)
                return End(1) with { SessionUnusable = true };

            var mayUse = DataScope.ModelFilter(WorkerName);
            // A resumed conversation starts with the model that answered it.
            _routes = [.. Routes(worker._all, worker._env,
                earlier?.RouteId ?? WorkerValues.Clean(settings?.Model)).Where(r => mayUse($"{r.Provider}/{r.Model}"))];
            if (_routes.Count == 0)
                return End(1, "free-http has no model to call: none of FreeHttp:Models has its provider enabled, with a key and free");

            _messages = earlier?.Messages ?? [Message("system", Instructions(settings?.ChatMode == true, _readOnly))];
            _messages.Add(Message("user", earlier is null ? $"Working directory: {root}\n\n{prompt}" : prompt));

            // The second time the model is told; the third it is out.
            RequestFingerprint repeated = new(), looping = new(3);
            for (var turn = 0; turn < Math.Max(1, _options.MaxTurns); turn++)
            {
                var (answer, route, failure) = await AskAsync(limit, ct).ConfigureAwait(false);
                if (answer is null)
                    return End(1, failure);
                _input += answer.Input;
                _output += answer.Output;
                if (answer.Text.Length > 0)
                {
                    _finalMessage = answer.Text;
                    if (settings?.StreamText == true)
                        await onProgress(new OutputLine(OutputStream.StdOut, JsonSerializer.Serialize(new { type = "text", text = answer.Text })))
                            .ConfigureAwait(false);
                }
                _messages.Add(Said(answer));

                if (answer.Calls.Count == 0 && answer.Cut)
                {
                    _messages.Add(Message("user", "Your answer was cut by its size limit. Go on from there, in smaller steps."));
                    continue;
                }
                if (answer.Calls.Count == 0)
                {
                    // Before it may end: what it left does not compile, and it has not been told that this matters.
                    if (!_compiles && !_askedToFix)
                    {
                        _askedToFix = true;
                        _messages.Add(Message("user", "Not done yet: the last compile check failed. Fix the errors it showed, or say why they are not yours, then finish."));
                        continue;
                    }
                    string? session = null;
                    if (keep)
                    {
                        session = resume ?? Guid.NewGuid().ToString("N");
                        worker._kept.Keep(session, root, new Conversation(_messages, route!.Id));
                    }
                    return End(0) with { SessionId = session };
                }

                var anchored = HarnessProfiles.IsAnchored(_options, FamilyOf(route!.Id));
                var (edited, switched) = (false, false);
                for (var i = 0; i < answer.Calls.Count; i++)
                {
                    var call = answer.Calls[i];
                    if (switched)
                    {
                        // A call without its answer is refused by the servers.
                        _messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = LoopSwitch.NotRun });
                        continue;
                    }
                    var (result, wrote, ended) = await RunToolAsync(call, anchored, $"f{turn}-{i}", ct).ConfigureAwait(false);
                    edited |= wrote;
                    if (wrote)
                        (repeated, looping) = (new(), new(3));
                    var told = !wrote && repeated.Observe(call.Name, result, call.Arguments);
                    var looped = !wrote && looping.Observe(call.Name, result, call.Arguments);
                    var next = looped ? NextAfterLoop(route) : null;
                    if (next is not null)
                        await onProgress(LoopSwitch.Line(route.Id)).ConfigureAwait(false);
                    if (ended is { } line)
                        await onProgress(line).ConfigureAwait(false);
                    if (next is not null)
                    {
                        await NoteAsync($"{route.Id} kept repeating the same calls, trying {next.Id}").ConfigureAwait(false);
                        _routes.Remove(route);
                        _at = _routes.IndexOf(next);
                        (repeated, looping, switched) = (new(), new(3), true);
                        result += "\n" + LoopSwitch.Notice;
                    }
                    else if (looped)
                    {
                        return End(1, $"{WorkerFailures.Stuck}: free-http repeated identical tool results without progress.") with { LoopDetected = true };
                    }
                    else if (told)
                    {
                        result += "\n" + LoopSwitch.Warning;
                    }
                    if (i == answer.Calls.Count - 1 && edited && anchored && !_checksAreSlow && settings?.CompileCheck is not null)
                        result += "\n\n" + await CompileAsync(ct).ConfigureAwait(false);
                    _messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = result });
                }
            }
            // No reason: that marks a run whose changes are discarded. Here they are kept and the verification decides.
            return End(1) with { StepLimitHit = true };
        }

        /// <summary>The model that takes over from one that loops; null when no other can answer within a minute or so.</summary>
        private FreeHttpRoute? NextAfterLoop(FreeHttpRoute looped)
        {
            var at = _routes.IndexOf(looped);
            var (now, tokens) = (worker._time.GetUtcNow(), Estimate());
            return _routes.Skip(at + 1).Concat(_routes.Take(at)).FirstOrDefault(r =>
                !worker._quarantine.IsQuarantined(r.Provider, r.Model, now)
                && !(r.MaxContextTokens is { } max && tokens > max)
                && worker._quota.CanAccept(r.Provider, r.Model, tokens) is var gate
                && (gate.Allowed || FreeQuotaPacing.WaitOf(gate, worker._time) is not null));
        }

        /// <summary>The next answer of the conversation, from the first model that gives one.</summary>
        private async Task<(Turn? Answer, FreeHttpRoute? Route, string? Failure)> AskAsync(TimeSpan limit, CancellationToken ct)
        {
            var first = true;
            while (_routes.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                Trim(_options.MaxContextTokens);
                var tokens = Estimate();
                string? blocked = null;
                TimeSpan? soonest = null;
                FreeHttpRoute? route = null;
                for (var tried = 0; tried < _routes.Count && route is null; tried++)
                {
                    var candidate = _routes[(_at + tried) % _routes.Count];
                    var now = worker._time.GetUtcNow();
                    if (worker._quarantine.IsQuarantined(candidate.Provider, candidate.Model, now))
                    {
                        blocked ??= $"{candidate.Id} is quarantined: its provider does not have it";
                        continue;
                    }
                    if (candidate.MaxContextTokens is { } max && tokens > max)
                    {
                        blocked ??= $"{candidate.Id} takes {max} tokens and the conversation has about {tokens}";
                        continue;
                    }
                    var gate = worker._quota.TryStart(candidate.Provider, candidate.Model, tokens);
                    if (gate.Allowed)
                    {
                        route = candidate;
                        _at = _routes.IndexOf(candidate);
                        continue;
                    }
                    if (FreeQuotaPacing.WaitOf(gate, worker._time) is { } back && (soonest is null || back < soonest))
                        soonest = back;
                    // A limit of the minute says more than a daily one: the worker is worth asking again soon.
                    if (blocked is null || gate.Reason?.Contains("daily", StringComparison.OrdinalIgnoreCase) == false)
                        blocked = gate.Reason ?? "free quota";
                }
                if (route is null)
                {
                    if (soonest is not { } wait || worker._time.GetElapsedTime(_started) + wait >= limit)
                    {
                        return (null, null, _limits.Settle() ?? (_lastError is null ? $"free-http: no free model can answer now: {blocked}" : $"{_lastError}; the other models: {blocked}"));
                    }
                    await NoteAsync($"waiting {Math.Ceiling(wait.TotalSeconds):F0}s for a free model ({blocked})").ConfigureAwait(false);
                    await Task.Delay(wait, worker._time, ct).ConfigureAwait(false);
                    continue;
                }

                if (!first)
                    _retries++;
                first = false;
                var (answer, failure) = await SendAsync(route, ct).ConfigureAwait(false);
                if (failure is null)
                {
                    _failures.Remove(route.Id); // only failures in a row count
                    return (answer, route, null);
                }

                if (!failure.Unsent)
                    _errors++;
                _lastError = $"free-http: {failure.Reason} ({route.Id})";
                var failures = _failures[route.Id] = _failures.GetValueOrDefault(route.Id) + 1;
                if (failure.Provider)
                    _routes.RemoveAll(r => r.Provider == route.Provider);
                else if (failure.Drop || failures >= MaxFailures)
                    _routes.Remove(route);
                else
                    _at++;
                if (_routes.Count == 0)
                    break;
                _at %= _routes.Count;
                await NoteAsync($"{route.Id} failed ({failure.Reason}), trying {_routes[_at].Id}").ConfigureAwait(false);
                if (_routes[_at] == route)
                    await Task.Delay(RetryPause, worker._time, ct).ConfigureAwait(false);
            }
            return (null, null, _limits.Settle() ?? _lastError ?? "free-http: no model left");
        }

        /// <summary>A 429 of a model. Under the job's free call control it is not called again in this run.</summary>
        private bool Limited(FreeHttpRoute route, DateTimeOffset until)
        {
            _limits.AddRateLimit(route.Provider, route.Model, until);
            return FreeCallContext.Current?.Enforcing == true;
        }

        private async Task<(Turn? Answer, Failure? Failure)> SendAsync(FreeHttpRoute route, CancellationToken ct)
        {
            using var limits = new SseWatch.Limits(_options.FirstTokenTimeoutSeconds, _options.InterTokenTimeoutSeconds, worker._time, ct);
            var (recorded, limited) = (false, false);
            void Record(long input = 0, bool daily = false, int? cooldown = null)
            {
                recorded = true;
                worker._quota.RecordAttempt(route.Provider, route.Model, input, limited, daily, cooldown);
            }
            try
            {
                var anchored = HarnessProfiles.IsAnchored(_options, FamilyOf(route.Id));
                var body = new JsonObject
                {
                    ["model"] = route.Model,
                    ["messages"] = new JsonArray([.. _messages.Select(m => m.DeepClone())]),
                    ["tools"] = FreeHttpTools.Declarations(_readOnly, anchored, !_readOnly && settings?.CompileCheck is not null),
                    ["stream"] = true,
                    ["stream_options"] = new JsonObject { ["include_usage"] = true },
                };
                using var request = new HttpRequestMessage(HttpMethod.Post, route.Endpoint)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("Authorization", $"Bearer {route.ApiKey}");
                using var response = await FreeCallContext.SendAsync(worker._http, request, HttpCompletionOption.ResponseHeadersRead,
                    limits.Token, route.Provider, route.Model, worker._quota, onSend: () => _requests++).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    limited = response.StatusCode == HttpStatusCode.TooManyRequests;
                    if (limited)
                        _rateLimits++;
                    var said = await response.Content.ReadAsStringAsync(limits.Token).ConfigureAwait(false);
                    var failure = FailureOf(route, response.StatusCode, said);
                    if (!limited)
                    {
                        Record();
                        return (null, failure);
                    }
                    var now = worker._time.GetUtcNow();
                    var daily = OpenRouterLimits.SaysDailyFreeLimit(said);
                    var seconds = OpenRouterClient.RetrySeconds(response, now);
                    Record(daily: daily, cooldown: daily ? null : seconds);
                    var until = daily ? worker._quota.GetSnapshot(route.Provider, route.Model).ResetsAt : now.AddSeconds(seconds);
                    return (null, failure with { Drop = Limited(route, until) });
                }

                var turn = await ReadAsync(response, limits, ct).ConfigureAwait(false);
                Record(turn.Answer?.Input ?? 0);
                return turn;
            }
            catch (FreeCallContext.Refused refused)
            {
                recorded = true; // never sent
                if (refused.Limit is null)
                    throw;
                // The cap is of the account, whatever the model.
                _limits.Add(refused.Limit);
                return (null, new Failure($"free calls of the job used up, {refused.Limit.Detail}", Provider: true, Unsent: true));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && FreeCallContext.Current?.Paused != true
                && (limits.Expired || ex is SseWatch.Stalled or HttpRequestException or IOException or JsonException))
            {
                if (limits.Expired || ex is SseWatch.Stalled)
                    _stalls++;
                return (null, new Failure(ex as SseWatch.Stalled is { } stall ? stall.Message
                    : limits.Expired ? limits.Stall().Message
                    : ex is JsonException ? "unreadable answer" : $"network error: {ex.Message}",
                    Drop: limited && Limited(route, worker._time.GetUtcNow().AddMinutes(1))));
            }
            finally
            {
                // Sent, so it counts, whatever ended it.
                if (!recorded)
                    Record();
            }
        }

        private Failure FailureOf(FreeHttpRoute route, HttpStatusCode status, string said)
        {
            var reason = $"HTTP {(int)status}: {ChatCompletionsProtocol.Clip(said)}";
            if (status == HttpStatusCode.NotFound)
            {
                // "No endpoints found that support tool use" is about this request: the model exists for others.
                if (!said.Contains("tool", StringComparison.OrdinalIgnoreCase))
                    worker._quarantine.Quarantine(route.Provider, route.Model, MissingModel, "model_not_found", worker._time.GetUtcNow());
                return new Failure(reason, Drop: true);
            }
            return status is HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden
                ? new Failure(reason, Provider: true)
                : new Failure(reason, Drop: status is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge);
        }

        /// <summary>Puts the pieces of the answer together: the text, and each tool call by its index.</summary>
        private static async Task<(Turn? Answer, Failure? Failure)> ReadAsync(
            HttpResponseMessage response, SseWatch.Limits limits, CancellationToken ct)
        {
            var text = new StringBuilder();
            var calls = new SortedDictionary<int, (string? Id, string Name, StringBuilder Arguments)>();
            long input = 0, output = 0;
            var slot = -1;
            var (ended, cut) = (false, false);
            if (ServerSentEvents.IsStream(response))
            {
                await using var stream = await response.Content.ReadAsStreamAsync(limits.Token).ConfigureAwait(false);
                await foreach (var line in SseWatch.ReadAsync(stream, limits, ct).ConfigureAwait(false))
                {
                    if (line.Error is { } error)
                        return (null, new Failure($"error in the answer: {ChatCompletionsProtocol.Clip(error.ToString())}"));
                    if (line.Data is ['{', ..])
                        Take(line.Data, "delta");
                    else
                        ended |= line.Data?.Trim() == "[DONE]";
                }
            }
            else
            {
                Take(await response.Content.ReadAsStringAsync(limits.Token).ConfigureAwait(false), "message");
                ended = true;
            }
            // Half an answer must not pass for the end of the work.
            if (!ended)
                return (null, new Failure("the answer was cut in the middle"));
            if (text.Length == 0 && calls.Count == 0)
                return (null, new Failure("empty answer"));
            return (new Turn(text.ToString().Trim(),
                [.. calls.Values.Select(c => new ToolCall(c.Id ?? $"call_{Guid.NewGuid():N}", c.Name, c.Arguments.ToString()))], input, output, cut), null);

            void Take(string json, string field)
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    input = Number(usage, "prompt_tokens") ?? input;
                    output = Number(usage, "completion_tokens") ?? output;
                }
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    return;
                if (Text(choices[0], "finish_reason") is { Length: > 0 } reason)
                    (ended, cut) = (true, reason == "length");
                if (!choices[0].TryGetProperty(field, out var said) || said.ValueKind != JsonValueKind.Object)
                    return;
                if (said.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    text.Append(content.GetString());
                if (!said.TryGetProperty("tool_calls", out var made) || made.ValueKind != JsonValueKind.Array)
                    return;
                foreach (var part in made.EnumerateArray())
                {
                    // Some servers leave the index out: there a new id is a new call.
                    if (Number(part, "index") is { } given)
                        slot = (int)given;
                    else if (slot < 0 || (WorkerValues.Clean(Text(part, "id")) is { } id && id != calls.GetValueOrDefault(slot).Id))
                        slot++;
                    var index = slot;
                    var call = calls.TryGetValue(index, out var known) ? known : (Id: null, Name: "", Arguments: new StringBuilder());
                    call.Id ??= WorkerValues.Clean(Text(part, "id"));
                    if (part.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                    {
                        call.Name = WorkerValues.Clean(Text(function, "name")) ?? call.Name;
                        call.Arguments.Append(Text(function, "arguments"));
                    }
                    calls[index] = call;
                }
            }
        }

        /// <returns>With the line that reports the end of the call, for the caller to send; null when it did not start.</returns>
        private async Task<(string Result, bool Wrote, OutputLine? Ended)> RunToolAsync(ToolCall call, bool anchored, string id, CancellationToken ct)
        {
            JsonDocument arguments;
            try
            {
                arguments = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments);
            }
            catch (JsonException)
            {
                return ("Tool error: the arguments are not valid JSON.", false, null);
            }
            using (arguments)
            {
                await onProgress(new OutputLine(OutputStream.StdOut, GeminiWorker.ProgressLine(call.Name, arguments.RootElement, id))).ConfigureAwait(false);
                var wrote = false;
                string result;
                if (call.Name == FreeHttpTools.CheckCompile && !_readOnly && settings?.CompileCheck is not null)
                    result = await CompileAsync(ct).ConfigureAwait(false);
                else
                    (result, wrote) = FreeHttpTools.Run(root, call.Name, arguments.RootElement, _readOnly, anchored, _changed, ct);
                return (result, wrote, new OutputLine(OutputStream.StdOut, GeminiWorker.EndLine(id, result, wrote)));
            }
        }

        private async Task<string> CompileAsync(CancellationToken ct)
        {
            var started = worker._time.GetTimestamp();
            try
            {
                var said = await settings!.CompileCheck!(ct).ConfigureAwait(false);
                _compiles = !said.StartsWith(CompileFailed, StringComparison.Ordinal);
                return said;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // What cannot be checked does not hold the worker: the verification of the task still runs.
                _compiles = _checksAreSlow = true;
                return $"The compile check could not run: {ex.Message}";
            }
            finally
            {
                _checksAreSlow |= worker._time.GetElapsedTime(started) > SlowCheck;
            }
        }

        /// <summary>
        /// Keeps the conversation inside the context of the model: the oldest results of tools go first, since they can be asked
        /// again. The calls stay, for an answer without its call is refused.
        /// </summary>
        private void Trim(int maxTokens)
        {
            const string gone = "[left out to save space; call the tool again if you need it]";
            var budget = maxTokens > 0 ? maxTokens * 3L / 4 : long.MaxValue;
            var tokens = Estimate();
            foreach (var message in _messages.SkipLast(6))
            {
                if (tokens <= budget)
                    return;
                if ((string?)message["role"] != "tool" || (string?)message["content"] is not { } content || content.Length <= gone.Length)
                    continue;
                message["content"] = gone;
                tokens -= (content.Length - gone.Length) / 4;
            }
        }

        private long Estimate() => _messages.Sum(m => (long)m.ToJsonString().Length) / 4;

        private ValueTask NoteAsync(string text) => onProgress(new OutputLine(OutputStream.StdErr, $"free-http: {text}"));
    }

    /// <summary>What a failed <see cref="WorkerSettings.CompileCheck"/> starts with.</summary>
    public const string CompileFailed = "compile: failed";

    private static string Instructions(bool chat, bool readOnly) =>
        chat ? WorkerPrompts.ChatSystem
        : readOnly ? "You are a careful engineer reading a repository. Use the tools to look; you cannot change files. End with the answer."
        : "You are a careful engineer changing a repository through tools. Look at a file before you edit it, unless the task already shows it. Change only what the task needs, "
            + "in the style of the code around it. Call several tools at once when they do not depend on each other. "
            + "Keep going until the change is made: a plan or a question is not a result. Then end with a short summary, without calling a tool.";

    private static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };

    private static JsonObject Said(Turn answer)
    {
        var message = Message("assistant", answer.Text);
        if (answer.Calls.Count > 0)
            message["tool_calls"] = new JsonArray([.. answer.Calls.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id,
                ["type"] = "function",
                // Some servers parse the arguments of the history again, and refuse the request when they are broken.
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = IsObject(c.Arguments) ? c.Arguments : "{}" },
            })]);
        return message;
    }

    private static bool IsObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;
}
