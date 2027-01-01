using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
using Capataz.Core.Privacy;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// OpenCode CLI as a worker over free OpenRouter models (<c>opencode run --format json</c>). The prompt goes on stdin;
/// stdout carries one JSON event per line, while model and provider errors come as plain text on stderr. A model that is
/// rate limited, not found or not answering hands the run to the next one in <see cref="OpenCodeOptions.Models"/>; the run
/// fails as an exhausted quota only when none is left because of limits or missing models, not because one is down or was
/// left untried. The models are free, so the cost is always zero. With <paramref name="databasePath"/>
/// the CLI keeps its sessions there (OPENCODE_DB) instead of the user's own database, which another version may have migrated.
/// Runs at the same time spread over the models, the least busy first; with <paramref name="gateway"/> their requests to
/// OpenRouter also share its limit per minute, and wait for a slot instead of getting a 429.
/// </summary>
public sealed partial class OpenCodeWorker(
    OpenCodeOptions options, TimeProvider? time = null, Func<string, string?>? environment = null,
    string? databasePath = null, OpenRouterGateway? gateway = null, IFreeQuotaTracker? freeQuota = null,
    IModelQuarantine? quarantine = null, IModelCatalogDiscovery? catalog = null)
    : IWorker, IExecutableWorker, IWorkerDefaults
{
    public const string WorkerName = "opencode";

    /// <summary>A free model hosted by OpenCode Zen (<c>opencode/*</c>), separate from OpenRouter's allowance.</summary>
    public static bool IsOpenCodeFreeModel(string? model) =>
        model?.Trim() is { Length: > 0 } m
        && m.StartsWith("opencode/", StringComparison.OrdinalIgnoreCase)
        && OpenRouterLimits.IsFreeModel(m);

    private const string ApiKeyVariable = "OPENROUTER_API_KEY";

    /// <summary>Whether no model of the list can run without the OpenRouter key; other providers, such as OpenCode Zen, need none.</summary>
    internal static bool NeedsOpenRouterKey(IEnumerable<string> models) => models.All(m => OpenRouterName(m) is not null);
    private const string FreeRouter = "openrouter/free";
    private const int ErrorTailLines = 5;
    private const int ErrorTailChars = 600;
    private const int MaxRateLimitHits = 3;

    /// <summary>Failed model calls in a row, with no progress between them, before the next model takes the run.</summary>
    private const int MaxFailedCalls = 3;

    /// <summary>How many times a run that found the database of OpenCode locked starts again.</summary>
    private const int MaxLockedStarts = 5;

    /// <summary>How many times an answer cut at the output limit goes on in the same session.</summary>
    private const int MaxGoOns = 2;

    private const string GoOnPrompt =
        "Your last answer was cut at the output limit. Go on from where you stopped: decide quickly, think less and write the files now, "
        + "in several edits when one is long.";

    /// <summary>
    /// OpenCode cuts every answer at 32 thousand tokens, thinking included, even when the model allows more; its own limit still applies.
    /// Only for the free models: a higher limit makes a paid one reserve more credit.
    /// </summary>
    private const string OutputLimitVariable = "OPENCODE_EXPERIMENTAL_OUTPUT_TOKEN_MAX";
    private const string FreeOutputLimit = "128000";

    /// <summary>Dead models (no tokens, stalled or only failed calls) that end the list: each costs a whole wait, and the service is down.</summary>
    private const int MaxDeadModelsPerRun = 4;

    /// <summary>How long a model that just failed is left out of the next runs, while another one is not cooling down.</summary>
    private static readonly TimeSpan ModelCooldown = TimeSpan.FromMinutes(5);

    /// <summary>How long a model its provider does not serve is left out; kept across restarts.</summary>
    private static readonly TimeSpan MissingModelQuarantine = TimeSpan.FromHours(24);

    /// <summary>
    /// When to try again after OpenCode says that the allowance of its free models is used up. It is a window that slides, not a day,
    /// and a run does not say when it opens: a refused try costs a few seconds and no tokens.
    /// </summary>
    internal static readonly TimeSpan FreeAllowanceRetry = TimeSpan.FromMinutes(15);

    /// <summary>When each model that failed may be tried again, and whether it is out of its daily allowance until then.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Until, bool Daily)>
        _coolingUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many runs are on each model now.</summary>
    private readonly Dictionary<string, int> _running = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _databaseGate = new();
    private Task? _database;

    public string Name => WorkerName;
    public string Executable => options.Executable;
    public string? DefaultModel => WorkerValues.Clean(options.Models.FirstOrDefault());
    public string? DefaultEffort => null;

    /// <summary>
    /// The first OpenCode process creates or migrates the database, and others starting meanwhile fail on the half-made schema:
    /// one short command does it alone, once. When it fails the run goes on and says why.
    /// </summary>
    private Task DatabaseReadyAsync(string exe, string workingDirectory, Dictionary<string, string?> environment)
    {
        lock (_databaseGate)
        {
            // One that could not even start is not remembered: the next run tries again.
            if (_database is { IsFaulted: false })
                return _database;
            return _database = ProcessRunner.RunAsync(
                new ProcessSpec
                {
                    FileName = exe,
                    Arguments = ["session", "list"],
                    WorkingDirectory = workingDirectory,
                    StandardInput = "",
                    Environment = environment,
                },
                _ => ValueTask.CompletedTask, TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }

    /// <summary>
    /// Brings to <paramref name="index"/> the model of the rest of the list with the fewest runs, and counts this run on it.
    /// One that just failed in another run, or that OpenRouter would refuse now, goes last, and before it the free router, which draws any free model, however small.
    /// In a tie the order of the list decides, so a run alone gets the first.
    /// </summary>
    private string TakeModel(List<string> models, int index, bool keepOrder)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        lock (_running)
        {
            if (!keepOrder)
            {
                var best = models.Skip(index)
                    .OrderBy(m => (_coolingUntil.TryGetValue(m, out var cool) && cool.Until > now)
                        || (gateway is not null && OpenRouterName(m) is { } name && gateway.Refuses(name))
                        || (freeQuota is not null && IsOpenCodeFreeModel(m) && freeQuota.GetSnapshot("opencode", m).DailyExhausted))
                    .ThenBy(m => string.Equals(OpenRouterName(m), FreeRouter, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(m => _running.GetValueOrDefault(m))
                    .First();
                models.RemoveAt(models.IndexOf(best, index));
                models.Insert(index, best);
            }
            var model = models[index];
            _running[model] = _running.GetValueOrDefault(model) + 1;
            return model;
        }
    }

    private void ReleaseModel(string model)
    {
        lock (_running)
            _running[model]--;
    }

    /// <summary>The model as OpenRouter names it; null when OpenCode gets it from another provider.</summary>
    private static string? OpenRouterName(string model) =>
        model.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase) ? model["openrouter/".Length..] : null;

    /// <summary>The provider of a model and its name there, as the quarantine keeps them.</summary>
    private static (string Provider, string Model) ProviderOf(string model) =>
        OpenRouterName(model) is { } name ? ("openrouter", name)
        : model.IndexOf('/') is > 0 and var slash ? (model[..slash], model[(slash + 1)..])
        : (WorkerName, model);

    private bool Missing(string model, DateTimeOffset now)
    {
        var (provider, name) = ProviderOf(model);
        return quarantine?.IsQuarantined(provider, name, now) == true;
    }

    /// <summary>
    /// The models OpenRouter still lists, when its list is at hand. Its own routers (<c>openrouter/...</c>) are not checked,
    /// and a list that has none of them says more about the list than about the models.
    /// </summary>
    private List<string> Listed(List<string> models)
    {
        if (catalog?.GetCachedModels("openrouter") is not { Count: > 0 } known)
            return models;
        var names = known.Select(m => m.Model).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = models.Where(m => OpenRouterName(m) is not { } name
            || name.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase) || names.Contains(name)).ToList();
        return listed.Count > 0 ? listed : models;
    }

    /// <summary>The configuration that sends OpenCode's calls to OpenRouter through <paramref name="baseUrl"/>, over one already given.</summary>
    private static string ConfigWith(string? current, string baseUrl)
    {
        var root = Parsed(current);
        static JsonObject Child(JsonObject parent, string name)
        {
            if (parent[name] is JsonObject found)
                return found;
            var created = new JsonObject();
            parent[name] = created;
            return created;
        }
        Child(Child(Child(root, "provider"), "openrouter"), "options")["baseURL"] = baseUrl;
        return root.ToJsonString();
    }

    /// <summary>The agent of a chat: named here, so that no configuration of the user or of the repository redefines it.</summary>
    internal const string ChatAgent = "capataz-chat";

    /// <summary>
    /// The configuration of a chat, over one already given: an agent that only reads. A denied tool stays denied with
    /// <c>--dangerously-skip-permissions</c>; the last rule that matches wins, so the general one comes first.
    /// </summary>
    internal static string ChatConfig(string? current)
    {
        var root = Parsed(current);
        if (root["agent"] is not JsonObject agents)
            root["agent"] = agents = [];
        agents[ChatAgent] = new JsonObject
        {
            ["description"] = "Capataz chat",
            ["mode"] = "primary",
            ["prompt"] = WorkerPrompts.ChatSystem,
            ["permission"] = new JsonObject
            {
                ["*"] = "deny",
                ["read"] = new JsonObject { ["*"] = "allow", ["*.env"] = "deny", ["*.env.*"] = "deny", ["*.env.example"] = "allow" },
                ["glob"] = "allow",
                ["grep"] = "allow",
            },
        };
        return root.ToJsonString();
    }

    private static JsonObject Parsed(string? json)
    {
        try { return string.IsNullOrWhiteSpace(json) ? [] : JsonNode.Parse(json) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var key = environment is null ? Environment.GetEnvironmentVariable(ApiKeyVariable) : environment(ApiKeyVariable);
        // The requested model goes first; the configured ones remain as its fallback.
        var models = options.Models.Prepend(settings?.Model)
            .Select(WorkerValues.Clean)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(DataScope.ModelFilter(WorkerName))
            .ToList();
        if (models.Count == 0)
            return Failed("opencode: no model is configured (OpenCode:Models)");
        // Only the models of OpenRouter need its key: without one the others still serve.
        if (string.IsNullOrWhiteSpace(key) && models.RemoveAll(m => OpenRouterName(m) is not null) > 0 && models.Count == 0)
            return Failed($"opencode: authentication required: the environment variable {ApiKeyVariable} is not set");
        var clockNow = (time ?? TimeProvider.System).GetUtcNow();
        var served = models.Where(m => !Missing(m, clockNow)).ToList();
        if (served.Count == 0)
            return Failed("service unavailable: no opencode model is left: the provider does not serve "
                + $"{string.Join(", ", models)}. Each is tried again a day after it was not found; choose others in OpenCode:Models");
        models = Listed(served);

        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"Executable '{options.Executable}' of worker '{WorkerName}' was not found on PATH.");
        workingDirectory = RealPath.Resolve(workingDirectory);
        var processEnvironment = WorkerEnvironment.Overrides([ApiKeyVariable], workingDirectory);
        processEnvironment[ApiKeyVariable] = string.IsNullOrWhiteSpace(key) ? null : key;
        if (databasePath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            processEnvironment["OPENCODE_DB"] = databasePath;
            await DatabaseReadyAsync(exe, workingDirectory, processEnvironment).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        var chat = settings?.ChatMode == true || WorkerPrompts.IsReadOnly(prompt);
        prompt = WorkerPrompts.EnsureEditOnly(WorkerPrompts.ForRun(prompt, settings));
        var givenConfig = Environment.GetEnvironmentVariable("OPENCODE_CONFIG_CONTENT");
        if (chat)
            processEnvironment["OPENCODE_CONFIG_CONTENT"] = givenConfig = ChatConfig(givenConfig);

        // One time limit for the whole run, shared by every model tried.
        var cap = TimeSpan.FromSeconds(options.TimeoutSeconds);
        var limit = cap > TimeSpan.Zero && cap < timeLimit ? cap : timeLimit;
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var now = clock.GetUtcNow();
        var ready = new List<string>();
        var cooling = new List<(string Model, DateTimeOffset Until, bool Daily)>();
        foreach (var model in models)
        {
            if (_coolingUntil.TryGetValue(model, out var cool) && cool.Until > now)
                cooling.Add((model, cool.Until, cool.Daily));
            else if (freeQuota is not null && IsOpenCodeFreeModel(model)
                && freeQuota.GetSnapshot("opencode", model) is { DailyExhausted: true } snap)
                cooling.Add((model, snap.ResetsAt, true));
            else
                ready.Add(model);
        }
        if (ready.Count == 0 && cooling.Count > 0)
        {
            string reason = (cooling.All(c => c.Daily) ? "quota exceeded: free-models-per-day" : "HTTP 429: all models cooling down") + " · nova tentativa a partir de " + cooling.Min(c => c.Until).ToString("O");
            if (cooling.All(c => IsOpenCodeFreeModel(c.Model)))
                reason += $" · retry-after: {Math.Max(1, (int)(cooling.Min(c => c.Until) - now).TotalSeconds)}";
            return new WorkerResult(1, null, null, false, false, clock.GetElapsedTime(started), EstimatedCostUsd: 0m, FailureReason: reason);
        }
        var skippedDaily = cooling.Count(c => c.Daily);
        var skippedBriefly = cooling.Count - skippedDaily;
        var idleLimit = options.IdleTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(options.IdleTimeoutSeconds) : Timeout.InfiniteTimeSpan;
        // Until the model sends its first event, a shorter limit applies: one that hangs on the request never sends it.
        var firstLimit = options.FirstOutputTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(options.FirstOutputTimeoutSeconds) : idleLimit;
        var dead = 0;
        var limited = false;
        var down = false;
        TokenUsage? tokens = null;
        string? lastError = null;
        // Models out of their free allowance. Each is out on its own: after OpenRouter's daily 429 some free models still
        // answer, and the OpenCode Zen ones have an allowance of their own.
        var usedUp = 0;
        string? otherError = null;
        var lockedStarts = 0;
        var goOns = 0;
        string? session = null;
        var looped = false;
        static bool IsFree(string model) => OpenRouterLimits.IsFreeModel(model) || IsOpenCodeFreeModel(model);
        var apiCalls = ApiCallMetrics.Zero;
        var freeLimits = new FreeLimits();

        for (var i = 0; i < ready.Count; i++)
        {
            var remaining = limit - clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return new WorkerResult(-1, tokens, null, TimedOut: true, Cancelled: false, clock.GetElapsedTime(started),
                    EstimatedCostUsd: 0m, ErrorTail: lastError, ApiCalls: apiCalls);

            // A model asked for by name goes first; otherwise the runs in parallel spread over the list.
            var current = TakeModel(ready, i, keepOrder: session is not null || (i == 0 && WorkerValues.Clean(settings?.Model) is not null));
            using var release = new Released(() => ReleaseModel(current));

            // --title: without one OpenCode asks a paid model to name the session. --print-logs: a rate limit only
            // shows in the log, while OpenCode keeps retrying without ever exiting.
            List<string> arguments =
            [
                "run", "--format", "json", "-m", ready[i], "--dir", workingDirectory, "--dangerously-skip-permissions",
                "--title", "capataz", "--print-logs", "--log-level", "ERROR",
            ];
            if (session is not null)
                arguments.AddRange(["--session", session]);
            arguments.AddRange(options.Arguments);
            // Last, so it wins over an agent named in the options.
            if (chat)
                arguments.AddRange(["--agent", ChatAgent]);
            var attemptEnvironment = new Dictionary<string, string?>(processEnvironment);
            if (IsOpenCodeFreeModel(current) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OutputLimitVariable)))
                attemptEnvironment[OutputLimitVariable] = FreeOutputLimit;
            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                // On stdin only: cmd.exe would re-parse a prompt given as an argument to the .cmd shim.
                StandardInput = session is not null ? GoOnPrompt : looped ? $"{prompt}\n\n{LoopSwitch.Notice}" : prompt,
                Environment = attemptEnvironment,
            };

            // A loop of a free model does not make the job pay for the next one.
            var mayLeave = ready.Skip(i + 1).Any(m => IsFree(m) || !IsFree(current));
            var left = false;
            var run = new Transcript();
            await onProgress(new OutputLine(OutputStream.StdErr, $"opencode: running on {current}")).ConfigureAwait(false);
            var free = OpenRouterLimits.IsFreeModel(ready[i]);
            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stalled = false;
            var stalledAfter = TimeSpan.Zero;
            using var idle = clock.CreateTimer(_ =>
            {
                stalled = true;
                stalledAfter = run.Answered ? idleLimit : firstLimit;
                try { giveUp.Cancel(); } catch (ObjectDisposedException) { }
            }, null, firstLimit, Timeout.InfiniteTimeSpan);
            void Rearm(OpenRouterGateway.Lane? held) =>
                idle.Change(held is { Waiting: true } ? Timeout.InfiniteTimeSpan : run.Answered ? idleLimit : firstLimit,
                    Timeout.InfiniteTimeSpan);
            OpenRouterGateway.Lane? opened = null;
            using var lane = gateway is null || OpenRouterName(current) is null ? null : gateway.Open(async wait =>
            {
                // Held here, not by the model: its silence limit stops meanwhile.
                Rearm(Volatile.Read(ref opened));
                if (wait is { } held)
                    await onProgress(new OutputLine(OutputStream.StdErr,
                        $"opencode: waiting {Math.Ceiling(held.TotalSeconds):F0}s for the per-minute limit of the free models"))
                        .ConfigureAwait(false);
            });
            var budgetScope = FreeCallContext.Current;
            if (IsOpenCodeFreeModel(current) || (lane is null && OpenRouterName(current) is not null))
                budgetScope?.MarkPartial();
            if (lane is null && OpenRouterName(current) is not null && budgetScope is { Enforcing: true } economy)
            {
                economy.Stop("OpenRouter gateway unavailable. Request accounting is unavailable.");
                throw new OperationCanceledException(economy.Token);
            }
            Volatile.Write(ref opened, lane);
            if (lane is not null)
                attemptEnvironment["OPENCODE_CONFIG_CONTENT"] = ConfigWith(givenConfig, lane.BaseUrl);
            var openCodeFree = IsOpenCodeFreeModel(current) && freeQuota is not null;
            var recordedSteps = 0;
            var process = await ProcessRunner.RunAsync(
                spec,
                async line =>
                {
                    // Log lines carry the whole request body: they are read here and never passed on.
                    var isLog = line.Stream == OutputStream.StdErr && LogLine().IsMatch(Ansi().Replace(line.Text, ""));
                    run.Read(line);
                    if (openCodeFree && run.Steps > recordedSteps)
                    {
                        while (recordedSteps < run.Steps)
                        {
                            freeQuota!.RecordAttempt("opencode", current, run.LastStepInputTokens,
                                rateLimited: false, dailyExhausted: false);
                            recordedSteps++;
                        }
                    }
                    // What the stopped model still says would count against the next one.
                    if (left)
                        return;
                    if (run.LoopDetected && mayLeave)
                    {
                        left = true;
                        await onProgress(LoopSwitch.Line(current)).ConfigureAwait(false);
                    }
                    if (!isLog)
                    {
                        Rearm(lane);
                        await onProgress(line).ConfigureAwait(false);
                    }
                    // OpenCode keeps retrying a 429: a used-up daily allowance will not come back during this run.
                    if (run.LoopDetected || (isLog && (run.RateLimitHits >= MaxRateLimitHits || run.FailedCalls >= MaxFailedCalls))
                        || (free && run.DailyFreeLimit))
                        await giveUp.CancelAsync().ConfigureAwait(false);
                },
                remaining,
                giveUp.Token).ConfigureAwait(false);

            apiCalls = apiCalls.Add(lane?.Snapshot());
            tokens = run.Tokens is { } used ? tokens?.Add(used) ?? used : tokens;
            lastError = run.ErrorTail;
            if (run.LoopDetected && !cancellationToken.IsCancellationRequested && !process.TimedOut)
            {
                looped = true;
                if (!left)
                    return Stuck();
                if (IsFree(current))
                    for (var k = ready.Count - 1; k > i; k--)
                        if (!IsFree(ready[k]))
                            ready.RemoveAt(k);
                // Not in its session: a model that reads the same calls over and over tends to make them too.
                session = null;
                await onProgress(new OutputLine(OutputStream.StdErr, $"opencode: {current} kept repeating the same calls, trying another model"))
                    .ConfigureAwait(false);
                continue;
            }
            // Several OpenCode processes starting together dispute its database, and the loser exits before calling the model.
            if (!process.TimedOut && !process.Cancelled && !run.Stopped && run.Tokens is null && run.FinalMessage is null
                && run.ErrorTail is { } startError && LockedDatabase().IsMatch(startError)
                && lockedStarts < MaxLockedStarts)
            {
                lockedStarts++;
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(200, 600) * lockedStarts), clock, cancellationToken)
                    .ConfigureAwait(false);
                i--;
                continue;
            }
            if (i > 0)
                apiCalls = apiCalls with { Retries = apiCalls.Retries + 1 };
            var dailyLimit = free && run.DailyFreeLimit;
            if (openCodeFree)
            {
                if (dailyLimit)
                    freeQuota!.RecordAttempt("opencode", current, 0, rateLimited: true, dailyExhausted: true);
                else if (recordedSteps == 0 && !process.Cancelled)
                    freeQuota!.RecordAttempt("opencode", current, run.Tokens?.InputTokens ?? 0,
                        rateLimited: run.RateLimitHits > 0, dailyExhausted: false);
            }
            if (dailyLimit)
            {
                usedUp++;
                if (current.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase))
                {
                    for (var k = ready.Count - 1; k > i; k--)
                    {
                        if (!ready[k].StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase) || !OpenRouterLimits.IsFreeModel(ready[k]))
                        {
                            continue;
                        }
                        _coolingUntil[ready[k]] = (new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date.AddDays(1), TimeSpan.Zero), true);
                        ready.RemoveAt(k);
                        usedUp++;
                    }
                }
            }
            var gaveUp = (run.RateLimitHits >= MaxRateLimitHits || run.FailedCalls >= MaxFailedCalls || dailyLimit || stalled)
                && !cancellationToken.IsCancellationRequested && !process.TimedOut;
            var interrupted = !gaveUp && (process.TimedOut || process.Cancelled);
            var succeeded = !interrupted && run.Stopped && !run.HasError;
            if (succeeded)
                _coolingUntil.TryRemove(ready[i], out _);
            if (!succeeded && !interrupted && lane?.Limits.Nearest is { } lost)
            {
                freeLimits.Add(lost);
                var capped = lane.Capped;
                // Running out of free calls does not make the job pay for the next ones.
                for (var k = ready.Count - 1; k > i; k--)
                    if (!OpenRouterLimits.IsFreeModel(ready[k]) || (capped && OpenRouterName(ready[k]) is not null))
                        ready.RemoveAt(k);
                if (capped)
                {
                    // Only this job is at its cap: the models stay open to the runs of the others.
                    if (i + 1 < ready.Count)
                        await onProgress(new OutputLine(OutputStream.StdErr,
                            $"opencode: the free calls of the job on OpenRouter are used up ({lost.Detail}), trying another model"))
                            .ConfigureAwait(false);
                    continue;
                }
            }
            if (!succeeded && !interrupted && (run.ModelUnavailable || run.ServerError || dailyLimit || gaveUp))
            {
                limited |= run.ModelUnavailable;
                if (stalled)
                    lastError = $"{ready[i]} gave no output for {(int)stalledAfter.TotalSeconds}s {lastError}".TrimEnd();
                if (!dailyLimit)
                {
                    otherError = lastError;
                    down |= !run.ModelUnavailable;
                }
                if (run.ModelMissing)
                {
                    var (provider, name) = ProviderOf(current);
                    quarantine?.Quarantine(provider, name, MissingModelQuarantine, "model_not_found", clock.GetUtcNow());
                }
                // OpenRouter's free allowance comes back at 00:00 UTC: until then the model is left out.
                _coolingUntil[ready[i]] = dailyLimit
                    ? (IsOpenCodeFreeModel(current) ? clock.GetUtcNow() + FreeAllowanceRetry : new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date.AddDays(1), TimeSpan.Zero), true)
                    : (clock.GetUtcNow() + ModelCooldown + TimeSpan.FromSeconds(Random.Shared.Next(0, 16)), false);
                // A quick refusal (404, 429, an exit with an error) costs no wait: it neither counts nor clears the count.
                if (!dailyLimit && run.Tokens is null && (stalled || run.FailedCalls >= MaxFailedCalls))
                    dead++;
                if (dead >= MaxDeadModelsPerRun)
                    break;
                // Which one comes next depends on what the other runs are using: the next pass says it.
                if (i + 1 < ready.Count)
                    await onProgress(new OutputLine(OutputStream.StdErr, dailyLimit
                        ? $"opencode: the free allowance of {ready[i]} is used up, trying another model"
                        : $"opencode: model {ready[i]} is unavailable, trying another model ({lastError})")).ConfigureAwait(false);
                continue;
            }

            // Long thinking may use up the whole answer before a file is written: what it thought and read is still in the session.
            if (!succeeded && !interrupted && !run.HasError && run is { CutShort: true, SessionId: not null } && goOns < MaxGoOns)
            {
                goOns++;
                session = run.SessionId;
                await onProgress(new OutputLine(OutputStream.StdErr, "opencode: the answer was cut at the output limit, going on in the same session"))
                    .ConfigureAwait(false);
                i--;
                continue;
            }

            var exitCode = succeeded ? 0 : process.ExitCode != 0 ? process.ExitCode : 1;
            // A timeout or cancellation is reported by its own flag, without a reason of this worker.
            var reason = succeeded || interrupted ? null
                : run.HasError ? $"opencode: {run.ErrorTail}"
                : $"opencode ended without finishing its answer (exit code {process.ExitCode}) {run.ErrorTail}".TrimEnd();
            return new WorkerResult(
                exitCode,
                tokens,
                run.FinalMessage,
                process.TimedOut,
                process.Cancelled,
                clock.GetElapsedTime(started),
                EstimatedCostUsd: 0m,
                ErrorTail: run.ErrorTail,
                FailureReason: reason,
                ApiCalls: apiCalls);
        }

        // A model still answers, only not well: this is not the quota of the account.
        if (looped)
            return Stuck();
        if (freeLimits.Settle() is { } noRoute)
            return new WorkerResult(1, tokens, null, TimedOut: false, Cancelled: false, clock.GetElapsedTime(started),
                EstimatedCostUsd: 0m, ErrorTail: noRoute, FailureReason: noRoute, ApiCalls: apiCalls);

        WorkerResult Stuck() => new(1, tokens, null, false, false, clock.GetElapsedTime(started),
            FailureReason: "stuck_loop: OpenCode repeated identical tool results without progress.",
            ApiCalls: apiCalls, LoopDetected: true);

        // Skipped models count as out of their allowance only when that is why they are cooling down.
        var spent = usedUp + skippedDaily;
        var all = string.Join(", ", models);
        return new WorkerResult(1, tokens, null, TimedOut: false, Cancelled: false, clock.GetElapsedTime(started),
            EstimatedCostUsd: 0m, ErrorTail: lastError,
            ApiCalls: apiCalls,
            FailureReason: spent == models.Count
                ? $"quota exceeded: the daily limit of free models (free-models-per-day) is used up and no other model is left ({all}). Last error: {lastError}"
                    + (models.All(IsOpenCodeFreeModel) ? $" · retry-after: {(int)FreeAllowanceRetry.TotalSeconds}" : "")
                : dead >= MaxDeadModelsPerRun
                ? $"service unavailable: {dead} opencode models did not answer, so no other was tried ({all}). Last error: {lastError}"
                // Part of the list is only down or briefly limited: the quota circuit, which stays open for hours, is not for it.
                : spent > 0
                ? down
                    ? $"service unavailable: no opencode model answered; {spent} of {models.Count} are out of their free allowance. Last error: {otherError}"
                    : $"HTTP 429: no opencode model answered; {spent} of {models.Count} are out of their free allowance. Last error: {otherError}"
                : !limited || down
                ? $"service unavailable: every opencode model failed or stopped answering ({all}). Last error: {lastError}"
                : skippedBriefly > 0
                ? $"HTTP 429: no opencode model answered; {skippedBriefly} of {models.Count} were left cooling down ({all}). Last error: {lastError}"
                : $"quota exceeded: every opencode model is rate limited or unavailable ({all}). Last error: {lastError}");
    }

    private sealed class Released(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private static WorkerResult Failed(string reason) =>
        new(1, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero, EstimatedCostUsd: 0m,
            ErrorTail: reason, FailureReason: reason, ApiCalls: ApiCallMetrics.Zero);

    /// <summary>What one run of the CLI said, read line by line; unknown events and fields are ignored.</summary>
    private sealed class Transcript
    {
        private readonly List<string> _texts = [];
        private readonly Queue<string> _errors = new();
        private string? _firstError;

        public TokenUsage? Tokens { get; private set; }
        public int Steps { get; private set; }
        public long LastStepInputTokens { get; private set; }
        public bool Stopped { get; private set; }

        /// <summary>The last step ended at the output limit.</summary>
        public bool CutShort { get; private set; }
        public string? SessionId { get; private set; }

        /// <summary>The model sent an event that is not an error: it is answering.</summary>
        public bool Answered { get; private set; }
        public bool HasError { get; private set; }
        public bool ModelUnavailable { get; private set; }

        /// <summary>The provider does not serve the model: it is not a matter of waiting.</summary>
        public bool ModelMissing { get; private set; }
        public int RateLimitHits { get; private set; }

        /// <summary>Model calls that failed for a reason other than a rate limit since the last event of the run.</summary>
        public int FailedCalls { get; private set; }

        /// <summary>The provider answered with a 5xx: it is down, whatever the key or the request.</summary>
        public bool ServerError { get; private set; }

        /// <summary>The account's daily allowance of free models is used up (<c>free-models-per-day</c>).</summary>
        public bool DailyFreeLimit { get; private set; }

        /// <summary>
        /// Only an error's own text is read for the daily limit: the model's answer and the request body in the logs may
        /// quote "free-models-per-day" (a task about this very limit) without the limit being hit.
        /// </summary>
        private void NoteDailyLimit(string? errorText)
        {
            if (!OpenRouterLimits.SaysDailyFreeLimit(errorText))
                return;
            DailyFreeLimit = true;
            ModelUnavailable = true;
        }

        /// <summary>An account that does not allow the model is told apart: changing a setting there brings it back at once.</summary>
        private void NoteMissing(string text) => ModelMissing |= NotServed().IsMatch(text) && !AccountPolicy().IsMatch(text);

        /// <summary>The provider's answer in a log line (<c>error.error="..."</c>, <c>"responseBody":"..."</c>), without the request body.</summary>
        private static string LogErrorText(string text) =>
            string.Join(' ', LogErrorPart().Matches(text).Select(m => m.Groups[1].Value));

        public string? FinalMessage => _texts.Count > 0 ? string.Join('\n', _texts).Trim() : null;

        /// <summary>The first error, which names it, followed by the last lines (usually a stack trace).</summary>
        public string? ErrorTail
        {
            get
            {
                if (_errors.Count == 0)
                    return null;
                IEnumerable<string> lines = _firstError is null || _errors.Contains(_firstError)
                    ? _errors
                    : _errors.Prepend(_firstError);
                var text = string.Join(' ', lines);
                return text.Length <= ErrorTailChars ? text : text[..ErrorTailChars] + "…";
            }
        }

        public void Read(OutputLine line)
        {
            var text = Ansi().Replace(line.Text, "").Trim();
            if (text.Length == 0)
                return;

            if (line.Stream == OutputStream.StdErr && LogLine().IsMatch(text))
            {
                ReadLog(text);
                return;
            }

            if (line.Stream == OutputStream.StdErr)
            {
                var isError = ErrorLine().IsMatch(text);
                HasError |= isError;
                Keep(text, isError);
                ServerError |= isError && ServerFailure().IsMatch(text);
                var unavailable = Unavailable().IsMatch(text);
                ModelUnavailable |= unavailable;
                if (isError || unavailable)
                {
                    NoteDailyLimit(text);
                    NoteMissing(text);
                }
                return;
            }

            if (text.StartsWith('{'))
            {
                try
                {
                    using var json = JsonDocument.Parse(text);
                    ReadEvent(json.RootElement);
                    return;
                }
                catch (JsonException)
                {
                    // Not an event: plain output.
                }
            }

            // Plain output is only progress, unless it says the model cannot be used.
            if (Unavailable().IsMatch(text))
            {
                ModelUnavailable = true;
                Keep(text, isError: true);
            }
        }

        /// <summary>
        /// Only the model calls of the session matter; other log errors (an MCP server that is down) do not fail the run.
        /// Quotes inside the request body are escaped, so an unescaped statusCode is the provider's answer.
        /// </summary>
        private void ReadLog(string text)
        {
            // OpenCode 1.19 names the call by its message and gives no status, only the text of the error.
            if (text.Contains("message=\"stream error\"", StringComparison.Ordinal))
            {
                NoteDailyLimit(LogErrorText(text));
                var limited = DailyFreeLimit || Unavailable().IsMatch(text);
                Keep(limited ? "opencode: the model call failed (status 429)" : "opencode: the model call failed", isError: false);
                if (limited)
                {
                    RateLimitHits++;
                    ModelUnavailable = true;
                }
                else
                    FailedCalls++;
                return;
            }
            if (!text.Contains("service=llm ", StringComparison.Ordinal))
                return;
            NoteDailyLimit(LogErrorText(text));
            var status = LogStatus().Match(text);
            if (status.Success)
                Keep($"opencode: the model call failed (status {status.Groups[1].Value})", isError: false);
            if (status.Success && status.Groups[1].Value == "429")
            {
                RateLimitHits++;
                ModelUnavailable = true;
            }
            else if (status.Success && status.Groups[1].Value[0] == '5')
                FailedCalls++;
        }

        public bool LoopDetected { get; private set; }
        private RequestFingerprint _recentTool = new(3);

        private void ReadEvent(JsonElement root)
        {
            var type = Text(root, "type");
            var part = Child(root, "part");

            if (type == "tool_use" && part is { } tool && FreeCallContext.Current is { Enforcing: true })
            {
                var name = Text(tool, "tool");
                if (name is not null && Child(tool, "state") is { } state
                    && state.TryGetProperty("input", out var input)
                    && (name is "read" or "glob" or "grep" or "list" || Text(state, "status") == "error")
                    && (Text(state, "output") ?? Text(state, "error")) is { } result)
                {
                    if (_recentTool.Observe(name, result, WorkerActivityParser.Fingerprint(input) ?? ""))
                        LoopDetected = true;
                }
                else
                    _recentTool = new(3);
            }

            if (type == "error")
            {
                var message = Describe(root);
                HasError = true;
                Keep(message, isError: true);
                ModelUnavailable |= Unavailable().IsMatch(message);
                ServerError |= ServerFailure().IsMatch(message);
                NoteDailyLimit(message);
                NoteMissing(message);
                return;
            }

            Answered = true;
            FailedCalls = 0;
            if (type == "text" && part is { } textPart && Text(textPart, "text") is { Length: > 0 } said)
                _texts.Add(said);
            SessionId ??= Text(root, "sessionID");
            if (type == "step_finish" && part is { } finished)
            {
                Stopped |= Text(finished, "reason") == "stop";
                CutShort = Text(finished, "reason") == "length";
            }

            var usage = (part is { } p ? Child(p, "tokens") ?? Child(p, "usage") : null)
                ?? Child(root, "tokens") ?? Child(root, "usage");
            TokenUsage? readUsage = null;
            if (usage is { ValueKind: JsonValueKind.Object } counts)
            {
                readUsage = ReadUsage(counts);
                Tokens = Tokens?.Add(readUsage) ?? readUsage;
            }
            if (type == "step_finish")
            {
                LastStepInputTokens = readUsage?.InputTokens ?? 0;
                Steps++;
            }
        }

        /// <summary>
        /// OpenCode counts the cache apart from the input and the reasoning apart from the output; both are added back.
        /// The OpenAI-style names already include them.
        /// </summary>
        private static TokenUsage ReadUsage(JsonElement usage)
        {
            if (Child(usage, "input") is not null || Child(usage, "output") is not null)
            {
                var cache = Child(usage, "cache");
                var cacheRead = cache is { } r ? Number(r, "read") : 0;
                var cacheWrite = cache is { } w ? Number(w, "write") : 0;
                var reasoning = Number(usage, "reasoning");
                return new TokenUsage(
                    Number(usage, "input") + cacheRead + cacheWrite, cacheRead, cacheWrite,
                    Number(usage, "output") + reasoning, reasoning);
            }

            return new TokenUsage(
                Number(usage, "input_tokens") + Number(usage, "prompt_tokens"), 0, 0,
                Number(usage, "output_tokens") + Number(usage, "completion_tokens"), 0);
        }

        private static string Describe(JsonElement root)
        {
            var error = Child(root, "error") ?? Child(root, "part") ?? root;
            if (error.ValueKind == JsonValueKind.String)
                return error.GetString()!;

            var data = Child(error, "data");
            var name = Text(error, "name") ?? "Error";
            var message = (data is { } d ? Text(d, "message") : null) ?? Text(error, "message");
            if (message is null)
                return $"{name}: {error.GetRawText()}";
            var status = data is { } s ? Number(s, "statusCode") : 0;
            return status > 0 ? $"{name}: {message} (status {status})" : $"{name}: {message}";
        }

        private void Keep(string text, bool isError)
        {
            if (isError)
                _firstError ??= text;
            _errors.Enqueue(text);
            if (_errors.Count > ErrorTailLines)
                _errors.Dequeue();
        }

        private static JsonElement? Child(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
                && value.ValueKind != JsonValueKind.Null ? value : null;

        private static string? Text(JsonElement element, string property) =>
            Child(element, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

        private static long Number(JsonElement element, string property) =>
            Child(element, property) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number)
                ? number
                : 0;
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"^(?:(?:DEBUG|INFO|WARN|ERROR)\s+|timestamp=)\d{4}-\d\d-\d\dT")]
    private static partial Regex LogLine();

    [GeneratedRegex(@"""statusCode"":(\d{3})")]
    private static partial Regex LogStatus();

    [GeneratedRegex(@"(?:error\.error=|""responseBody"":)""((?:\\.|[^""\\])*)""")]
    private static partial Regex LogErrorPart();

    /// <summary>"Error: ...","AI_APICallError: ..." or a line that starts with an error's name.</summary>
    [GeneratedRegex(@"\w*Error\s*:|^\w+Error\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ErrorLine();

    /// <summary>The database was busy when the CLI opened it; newer versions only name the query that failed.</summary>
    [GeneratedRegex(@"database is locked|Failed to run the query 'PRAGMA journal_mode", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LockedDatabase();

    /// <summary>
    /// The provider is down; "DEGRADED function" is an upstream outage OpenRouter passes on as a 400. OpenCode 1.19 ends the
    /// run with "Unexpected server error" when the upstream dropped the model, and only its log says so.
    /// </summary>
    [GeneratedRegex(@"(?:status(?:code)?|HTTP(?:/[\d.]+)?|code)[""']?\s*[:=(]?\s*5\d\d\b|overloaded|service unavailable|bad gateway|degraded function|unexpected server error",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerFailure();

    /// <summary>The model is rate limited or not served (a 404 of the model call: the provider took it down): another one may work.</summary>
    [GeneratedRegex(
        @"rate[ _-]?limit|too many requests|free-models-per-|free usage limit reached|FreeUsageLimitError|(?:status(?:code)?|HTTP(?:/[\d.]+)?|code)[""']?\s*[:=(]?\s*(?:429|404)\b|ProviderModelNotFoundError|no endpoints found|is not a valid model id",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Unavailable();

    /// <summary>The ways a provider says it has no such model.</summary>
    [GeneratedRegex(@"(?:status(?:code)?|HTTP(?:/[\d.]+)?|code)[""']?\s*[:=(]?\s*404\b|ProviderModelNotFoundError|no endpoints found|is not a valid model id",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotServed();

    [GeneratedRegex(@"data policy|privacy|guardrail", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AccountPolicy();
}
