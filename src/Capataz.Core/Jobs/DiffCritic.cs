using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed record CriticRequest(
    string RepoPath,
    string Prompt,
    string Diff,
    string ExecutedWorker,
    string? Branch = null,
    IReadOnlyList<string>? ModifiedTests = null);

public interface IDiffCritic
{
    Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct);
}

/// <summary>
/// Read-only cross-model diff reviewer. Chooses a reviewer CLI different from the worker that implemented the change
/// when possible and parses structured findings; missing executables or CLI errors never fail the job.
/// </summary>
public sealed class DiffCritic(
    IOptions<CapatazOptions> options,
    ILogger<DiffCritic>? logger = null,
    TimeProvider? time = null,
    IWorkerHealth? health = null,
    IBudgetGuard? budget = null,
    ProcessSlots? slots = null,
    CodexAppServerClient? appServer = null,
    IOllamaClient? ollama = null,
    IGeminiClient? gemini = null,
    IOpenRouterClient? openRouter = null,
    IRouteSelector? selector = null,
    IRouteShadowSink? shadowSink = null,
    IWorkerCatalog? catalog = null,
    WorkerRegistry? workers = null) : IDiffCritic
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private static readonly string ReviewSchema = JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new Dictionary<string, object>
        {
            ["approved"] = new { type = "boolean" },
            ["summary"] = new { type = "string" },
            ["findings"] = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    properties = new Dictionary<string, object>
                    {
                        ["severity"] = new { type = "string", @enum = new[] { "blocking", "warning", "note" } },
                        ["file"] = new { type = "string" },
                        ["message"] = new { type = "string" },
                    },
                    required = new[] { "severity", "file", "message" },
                },
            },
        },
        required = new[] { "approved", "summary", "findings" },
    });

    public async Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
    {
        var o = options.Value;
        var critic = o.Critic;
        var provider = ChooseProvider(request.ExecutedWorker, critic, w => FamilyOf(w, o));
        if (string.IsNullOrWhiteSpace(request.Diff))
            return new CriticReview(true, "Nenhuma alteração para revisar.", [], provider, 0);
        if (string.IsNullOrWhiteSpace(FilterDiff(request.Diff, out var omitted)) && omitted.Count > 0)
            return new CriticReview(true, "Só lockfiles e arquivos gerados: nada para revisar.", [], provider, 0);

        provider = await ApplyRouteSelectorAsync(request, o, provider, ct).ConfigureAwait(false);

        // A provider with an open circuit or without budget would only fail: the other one reviews.
        var available = await FirstAvailableAsync(provider, critic, ct).ConfigureAwait(false);
        if (available is null)
        {
            logger?.LogInformation("DiffCritic skipped: no provider is available (circuit open or out of budget).");
            return null;
        }
        provider = available;

        var isOllama = provider.Equals("ollama", StringComparison.OrdinalIgnoreCase);
        var isGemini = provider.Equals("gemini", StringComparison.OrdinalIgnoreCase);
        var isOpenRouter = provider.Equals("openrouter", StringComparison.OrdinalIgnoreCase);
        var viaAppServer = appServer is not null && provider.Equals("codex", StringComparison.OrdinalIgnoreCase);
        var acpWorker = workers?.Find(provider) as AcpWorker;
        string? exe = null;
        if (!isOllama && !isGemini && !isOpenRouter && !viaAppServer && acpWorker is null)
        {
            var exeName = !string.IsNullOrWhiteSpace(critic.Executable)
                ? critic.Executable!
                : provider.ToLowerInvariant() switch
                {
                    "codex" => o.CodexExecutable,
                    "claude" => o.Lead.Executable,
                    "dsh" => o.Dsh.Executable,
                    _ => provider,
                };
            exe = ExecutableResolver.Resolve(exeName);
            if (exe is null)
            {
                logger?.LogInformation("DiffCritic skipped: executable '{Exe}' for provider '{Provider}' not found.", exeName, provider);
                return null;
            }
        }

        var prompt = BuildPrompt(request, critic.MaxDiffChars);
        var started = _time.GetTimestamp();
        var timeout = TimeSpan.FromSeconds(Math.Max(5, critic.TimeoutSeconds));
        try
        {
            using var lease = slots is null ? null : await slots.AcquireAsync(ct).ConfigureAwait(false);
            TokenUsage? tokens = null;
            decimal? cost = null;
            string? rawJson;
            switch (provider.ToLowerInvariant())
            {
                case "codex":
                    (rawJson, tokens) = viaAppServer
                        ? await RunCodexAppServerAsync(appServer!, request.RepoPath, prompt, ReviewSchema, critic.Model, timeout, ct).ConfigureAwait(false)
                        : await RunCodexAsync(exe!, request.RepoPath, prompt, ReviewSchema, critic.Model, timeout, ct).ConfigureAwait(false);
                    if (tokens is not null && o.CodexPrice is { } price)
                        cost = PriceCalculator.Cost(
                            price,
                            tokens.CachedInputTokens,
                            Math.Max(0, tokens.InputTokens - tokens.CachedInputTokens),
                            tokens.OutputTokens,
                            _time.GetUtcNow());
                    break;
                case "claude":
                    (rawJson, tokens, cost) = await RunClaudeAsync(exe!, request.RepoPath, prompt, ReviewSchema, critic.Model ?? o.Lead.Model, timeout, ct).ConfigureAwait(false);
                    break;
                case "dsh":
                    (rawJson, tokens, cost) = await RunDshAsync(exe!, request.RepoPath, prompt, ReviewSchema, o.Dsh.Price, timeout, ct).ConfigureAwait(false);
                    break;
                case "ollama":
                    (rawJson, tokens, cost) = await RunOllamaAsync(ollama, prompt, ReviewSchema, critic.Model, timeout, ct).ConfigureAwait(false);
                    break;
                case "gemini":
                    (rawJson, tokens, cost) = await RunGeminiAsync(gemini, prompt, ReviewSchema, critic.Model, timeout, ct).ConfigureAwait(false);
                    break;
                case "openrouter":
                    (rawJson, tokens, cost) = await RunOpenRouterAsync(openRouter, prompt, ReviewSchema, o.OpenRouter.CriticModel, timeout, ct).ConfigureAwait(false);
                    break;
                default:
                    (rawJson, tokens, cost) = acpWorker is not null
                        ? await RunAcpAsync(acpWorker, request.RepoPath, prompt, ReviewSchema, timeout, ct).ConfigureAwait(false)
                        : (null, null, null);
                    break;
            }

            var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                // Provider ran without a usable answer (non-zero exit, timeout or empty output).
                if (acpWorker is not null || provider.ToLowerInvariant() is "codex" or "claude" or "dsh" or "ollama" or "gemini" or "openrouter")
                    SafeHealth(h => h.RecordFailure(provider, "critic: no response from provider"));
                return null;
            }
            // A valid response from the provider; a bad parse below is not the provider's fault.
            SafeHealth(h => h.RecordSuccess(provider));
            var review = ParseReview(rawJson, provider, elapsed);
            return review is not null && (tokens is not null || cost is not null)
                ? review with { Tokens = tokens, CostUsd = cost }
                : review;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "DiffCritic ({Provider}) failed; continuing without review findings.", provider);
            var failedProvider = provider;
            SafeHealth(h => h.RecordFailure(failedProvider, $"critic: {ex.Message}"));
            return null;
        }
    }

    /// <summary>
    /// Multidimensional routing for the Review action: shadow only records the comparison; active reorders the reviewer
    /// when the selector found one. Without selector or catalog, or in legacy mode, the legacy choice stands.
    /// </summary>
    private async Task<string> ApplyRouteSelectorAsync(CriticRequest request, CapatazOptions o, string legacy, CancellationToken ct)
    {
        var md = o.Router.Multidimensional;
        if (selector is null || catalog is null
            || string.Equals(md.Mode, RoutingModes.Legacy, StringComparison.OrdinalIgnoreCase))
            return legacy;
        try
        {
            var registered = catalog.All.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = new[] { o.Critic.Provider, o.Critic.FallbackProvider }
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().ToLowerInvariant())
                .Distinct()
                .Where(registered.Contains)
                .ToList();
            if (candidates.Count == 0)
                return legacy;

            var active = string.Equals(md.Mode, RoutingModes.Active, StringComparison.OrdinalIgnoreCase)
                && md.IsActiveFor(RouteAction.Review);
            var req = new RouteSelectionRequest(RouteAction.Review, request.RepoPath, candidates,
                AuthorModelFamily: FamilyOf(request.ExecutedWorker, o));
            var result = await RouteShadow.TryRecordAsync(selector, shadowSink, req, null, null,
                legacy, o.Critic.Model, null, active, ct).ConfigureAwait(false);
            if (active && result is { Found: true, Selected: { } selected })
                return selected.Provider.Trim().ToLowerInvariant();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogDebug(ex, "DiffCritic route selection failed; keeping the legacy reviewer.");
        }
        return legacy;
    }

    private void SafeHealth(Action<IWorkerHealth> action)
    {
        if (health is null)
            return;
        try { action(health); }
        catch (Exception ex) { logger?.LogDebug(ex, "DiffCritic could not record provider health."); }
    }

    public static string ChooseProvider(string executedWorker, CriticOptions critic)
    {
        var primary = critic.Provider?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(primary)) primary = "codex";
        if (!string.Equals(primary, executedWorker, StringComparison.OrdinalIgnoreCase))
            return primary;

        var fallback = critic.FallbackProvider?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(fallback) && !string.Equals(fallback, executedWorker, StringComparison.OrdinalIgnoreCase))
            return fallback;

        return primary;
    }

    /// <summary>
    /// Prefers the fallback when the primary is of the executed worker's family and the fallback is not; otherwise the
    /// rule by name applies.
    /// </summary>
    public static string ChooseProvider(string executedWorker, CriticOptions critic, Func<string, string> familyOf)
    {
        var primary = critic.Provider?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(primary)) primary = "codex";
        var fallback = critic.FallbackProvider?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(fallback))
        {
            var executed = familyOf(executedWorker);
            if (string.Equals(familyOf(primary), executed, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(familyOf(fallback), executed, StringComparison.OrdinalIgnoreCase))
                return fallback;
        }

        return ChooseProvider(executedWorker, critic);
    }

    /// <summary>
    /// The chosen provider when it can run; otherwise the other configured one that can. Null when none can: the
    /// circuit of the provider is open (<see cref="IWorkerHealth"/>) or its budget is spent.
    /// </summary>
    private async Task<string?> FirstAvailableAsync(string chosen, CriticOptions critic, CancellationToken ct)
    {
        var executedAside = new[] { chosen, critic.Provider, critic.FallbackProvider }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .Distinct();
        foreach (var candidate in executedAside)
            if (await CanRunAsync(candidate, ct).ConfigureAwait(false))
                return candidate;
        return null;
    }

    public static string FamilyOf(string worker, CapatazOptions o) =>
        string.Equals(worker, "ollama", StringComparison.OrdinalIgnoreCase)
            ? ModelFamilies.FromModel(o.Ollama.Model) ?? "ollama"
            : string.Equals(worker, "gemini", StringComparison.OrdinalIgnoreCase)
                ? ModelFamilies.FromModel(o.Gemini.Model) ?? "google"
                : string.Equals(worker, "openrouter", StringComparison.OrdinalIgnoreCase)
                    ? ModelFamilies.FromModel(o.OpenRouter.Models.FirstOrDefault()) ?? "openrouter"
                    : ModelFamilies.Of(WorkerDefaults.Resolve(worker, o), null);

    private async Task<bool> CanRunAsync(string provider, CancellationToken ct)
    {
        if (!WorkerDefaults.IsEnabled(provider, options.Value))
            return false;
        if (health is not null && !health.IsAvailable(provider))
            return false;
        if (provider == "ollama")
            return ollama is { IsEnabled: true };
        if (provider == "gemini")
            return gemini is { IsAvailable: true };
        if (provider == "openrouter")
            return openRouter is { IsEnabled: true };
        if (budget is null)
            return true;
        try
        {
            var decision = provider == "claude"
                ? await budget.CheckClaudeCallAsync(null, false, ct).ConfigureAwait(false)
                : await budget.CheckWorkerAsync(provider, [provider], null, null, false, ct).ConfigureAwait(false);
            return decision.Action != BudgetAction.Refuse;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "DiffCritic could not read the budget for {Provider}", provider);
            return true;
        }
    }

    /// <summary>
    /// Runs <paramref name="prompt"/> read-only on one specific provider ("codex", "claude", "dsh" or "ollama") and
    /// returns the raw answer asked to match <paramref name="schema"/>. Null when the provider cannot run (circuit open,
    /// budget spent, executable missing), timed out or failed: it never throws.
    /// </summary>
    internal async Task<string?> RunReadOnlyAsync(
        string provider, string repoPath, string prompt, string schema, CancellationToken ct)
    {
        var o = options.Value;
        var critic = o.Critic;
        provider = provider.Trim().ToLowerInvariant();
        try
        {
            if (!await CanRunAsync(provider, ct).ConfigureAwait(false))
                return null;

            var isCriticProvider = string.Equals(provider, critic.Provider?.Trim(), StringComparison.OrdinalIgnoreCase);
            var model = isCriticProvider ? critic.Model : null;
            var isOllama = provider == "ollama";
            var isGemini = provider == "gemini";
            var isOpenRouter = provider == "openrouter";
            var viaAppServer = appServer is not null && provider == "codex";
            var acpWorker = workers?.Find(provider) as AcpWorker;
            string? exe = null;
            if (!isOllama && !isGemini && !isOpenRouter && !viaAppServer && acpWorker is null)
            {
                var exeName = isCriticProvider && !string.IsNullOrWhiteSpace(critic.Executable)
                    ? critic.Executable!
                    : provider switch
                    {
                        "codex" => o.CodexExecutable,
                        "claude" => o.Lead.Executable,
                        "dsh" => o.Dsh.Executable,
                        _ => provider,
                    };
                exe = ExecutableResolver.Resolve(exeName);
                if (exe is null)
                {
                    logger?.LogInformation("Read-only run skipped: executable '{Exe}' for provider '{Provider}' not found.", exeName, provider);
                    return null;
                }
            }

            var timeout = TimeSpan.FromSeconds(Math.Max(5, critic.TimeoutSeconds));
            using var lease = slots is null ? null : await slots.AcquireAsync(ct).ConfigureAwait(false);
            switch (provider)
            {
                case "codex":
                    return viaAppServer
                        ? (await RunCodexAppServerAsync(appServer!, repoPath, prompt, schema, model, timeout, ct).ConfigureAwait(false)).Raw
                        : (await RunCodexAsync(exe!, repoPath, prompt, schema, model, timeout, ct).ConfigureAwait(false)).Raw;
                case "claude":
                    return (await RunClaudeAsync(exe!, repoPath, prompt, schema, model ?? o.Lead.Model, timeout, ct).ConfigureAwait(false)).Raw;
                case "dsh":
                    return (await RunDshAsync(exe!, repoPath, prompt, schema, o.Dsh.Price, timeout, ct).ConfigureAwait(false)).Raw;
                case "ollama":
                    return (await RunOllamaAsync(ollama, prompt, schema, model, timeout, ct).ConfigureAwait(false)).Raw;
                case "gemini":
                    return (await RunGeminiAsync(gemini, prompt, schema, model, timeout, ct).ConfigureAwait(false)).Raw;
                case "openrouter":
                    return (await RunOpenRouterAsync(openRouter, prompt, schema, o.OpenRouter.CriticModel, timeout, ct).ConfigureAwait(false)).Raw;
                default:
                    return acpWorker is not null
                        ? (await RunAcpAsync(acpWorker, repoPath, prompt, schema, timeout, ct).ConfigureAwait(false)).Raw
                        : null;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Read-only run ({Provider}) failed.", provider);
            return null;
        }
    }

    private static async Task<(string? Raw, TokenUsage? Tokens, decimal? Cost)> RunOllamaAsync(
        IOllamaClient? ollama, string prompt, string schema, string? model, TimeSpan timeout, CancellationToken ct)
    {
        if (ollama is null || !ollama.IsEnabled)
            return (null, null, null);
        var resp = await ollama.ChatAsync(prompt, schema, timeout, ct, model: model).ConfigureAwait(false);
        return (resp.Content, resp.Tokens, 0m);
    }

    private static async Task<(string? Raw, TokenUsage? Tokens, decimal? Cost)> RunGeminiAsync(
        IGeminiClient? gemini, string prompt, string schema, string? model, TimeSpan timeout, CancellationToken ct)
    {
        if (gemini is null || !gemini.IsAvailable)
            return (null, null, null);
        var effectiveModel = string.IsNullOrWhiteSpace(model) ? gemini.CriticModel : model.Trim();
        var resp = await gemini.GenerateAsync(prompt, schema, timeout, ct, model: effectiveModel, googleSearch: false,
            thinkingLevel: gemini.CriticEffort).ConfigureAwait(false);
        return (resp.Content, resp.Tokens, resp.CostUsd);
    }

    private static async Task<(string? Raw, TokenUsage? Tokens, decimal? Cost)> RunOpenRouterAsync(
        IOpenRouterClient? openRouter, string prompt, string schema, string? model, TimeSpan timeout, CancellationToken ct)
    {
        if (openRouter is null || !openRouter.IsEnabled)
            return (null, null, null);
        var effectiveModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var resp = await openRouter.ChatAsync(prompt, schema, timeout, ct, effectiveModel).ConfigureAwait(false);
        return (resp.Content, resp.Tokens, 0m);
    }

    private static async Task<(string? Raw, TokenUsage? Tokens, decimal? Cost)> RunAcpAsync(
        AcpWorker worker, string repoPath, string prompt, string schema, TimeSpan timeout, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine(WorkerPrompts.ReadOnly).AppendLine();
        sb.Append(prompt).AppendLine();
        sb.AppendLine("Respond ONLY with a single JSON object matching this schema:").AppendLine(schema);
        var res = await worker.RunAsync(repoPath, sb.ToString(), timeout, _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
        if (res.TimedOut || res.Cancelled || res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.FinalMessage))
            return (null, res.Tokens, res.EstimatedCostUsd);
        return (DshLead.ExtractJson(res.FinalMessage), res.Tokens, res.EstimatedCostUsd);
    }

    private static readonly string[] GeneratedFileNames =["package-lock.json", "pnpm-lock.yaml", "yarn.lock"];

    /// <summary>
    /// The diff without lockfiles and generated files (build output, minified or bundled assets, hunks that say
    /// "generated"): they take the budget of the review and show nothing the author wrote.
    /// </summary>
    public static string FilterDiff(string diff, out IReadOnlyList<string> omitted)
    {
        var removed = new List<string>();
        var kept = new StringBuilder();
        var section = new List<string>();

        void Flush()
        {
            if (section.Count == 0)
                return;
            if (IsGenerated(section, out var path))
                removed.Add(path);
            else
                foreach (var l in section) kept.Append(l).Append('\n');
            section.Clear();
        }

        foreach (var line in diff.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                Flush();
            section.Add(line);
        }
        Flush();

        omitted = removed;
        var text = kept.ToString().TrimEnd('\n');
        // A diff without "diff --git" headers (not from git) is kept as it came.
        return removed.Count == 0 ? diff : text;
    }

    private static bool IsGenerated(List<string> section, out string path)
    {
        path = PathOf(section[0]);
        if (!section[0].StartsWith("diff --git ", StringComparison.Ordinal))
            return false;

        var normalized = path.Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        if (GeneratedFileNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("wwwroot/app.js", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("wwwroot/app.css", StringComparison.OrdinalIgnoreCase)
            || normalized.Split('/').SkipLast(1).Any(s => s is "bin" or "obj"))
            return true;

        // Only hunk headers and the first lines of the file: a comment deep inside the code says nothing.
        var seenHunk = false;
        var body = 0;
        foreach (var line in section.Skip(1))
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                seenHunk = true;
                if (line.Contains("generated", StringComparison.OrdinalIgnoreCase))
                    return true;
                continue;
            }
            if (seenHunk && body++ < 5 && line.Length > 0 && line[0] is '+' or ' ' or '-'
                && (line.Contains("auto-generated", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("@generated", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Code generated", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static string PathOf(string header)
    {
        const string marker = " b/";
        var i = header.LastIndexOf(marker, StringComparison.Ordinal);
        return i >= 0 ? header[(i + marker.Length)..].Trim() : header.Replace("diff --git ", "").Trim();
    }

    public static string BuildPrompt(CriticRequest request, int maxDiffChars)
    {
        var filtered = FilterDiff(request.Diff, out var omitted);
        var diff = filtered.Length > maxDiffChars && maxDiffChars > 0
            ? filtered[..maxDiffChars] + "\n...[diff truncated]..."
            : filtered;
        if (omitted.Count > 0)
            diff = $"[Not shown (lockfiles/generated files): {string.Join(", ", omitted)}]\n" + diff;

        var sb = new StringBuilder();
        sb.AppendLine("You are an independent senior code reviewer examining the git diff produced by a coding agent.");
        sb.AppendLine("Identify only real bugs, regressions, security issues, missing edge cases, or violated requirements.");
        sb.AppendLine("Set approved=false only if there is at least one 'blocking' finding.");
        sb.AppendLine();
        sb.AppendLine("## Original request");
        sb.AppendLine(request.Prompt.Trim());
        sb.AppendLine();
        if (request.ModifiedTests is { Count: > 0 } modified)
        {
            sb.AppendLine("## Existing tests were changed");
            sb.AppendLine("The agent modified or deleted tests that already existed:");
            foreach (var test in modified)
                sb.AppendLine($"- {test}");
            sb.AppendLine("Report this as a 'blocking' finding unless the original request justifies changing those tests.");
            sb.AppendLine();
        }
        sb.AppendLine("## Diff");
        sb.AppendLine("```diff");
        sb.AppendLine(diff);
        sb.AppendLine("```");
        return sb.ToString();
    }

    public static CriticReview? ParseReview(string raw, string provider, long durationMs)
    {
        try
        {
            var json = DshLead.ExtractJson(raw);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                root = structured;
            else if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.String
                && resultEl.GetString() is { Length: > 0 } inner)
            {
                using var innerDoc = JsonDocument.Parse(DshLead.ExtractJson(inner));
                return ParseObject(innerDoc.RootElement, provider, durationMs);
            }

            return ParseObject(root, provider, durationMs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CriticReview? ParseObject(JsonElement root, string provider, long durationMs)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var approved = root.TryGetProperty("approved", out var app) && app.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? app.GetBoolean()
            : true;
        var summary = root.TryGetProperty("summary", out var sum) && sum.ValueKind == JsonValueKind.String
            ? sum.GetString()?.Trim() ?? ""
            : "";

        var findings = new List<CriticFinding>();
        if (root.TryGetProperty("findings", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var severity = item.TryGetProperty("severity", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()?.Trim().ToLowerInvariant() ?? "note"
                    : "note";
                if (severity is not ("blocking" or "warning" or "note"))
                    severity = "note";
                var file = item.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String
                    ? f.GetString()?.Trim() ?? ""
                    : "";
                var msg = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()?.Trim() ?? ""
                    : "";
                if (msg.Length > 0)
                    findings.Add(new CriticFinding(severity, file, msg));
            }
        }

        return new CriticReview(approved, summary, findings, provider, durationMs);
    }

    private static async Task<(string? Raw, TokenUsage? Tokens)> RunCodexAppServerAsync(
        CodexAppServerClient client, string repoPath, string prompt, string schema, string? model, TimeSpan timeout, CancellationToken ct)
    {
        var sb = new StringBuilder(prompt);
        sb.AppendLine().AppendLine("Respond ONLY with a single JSON object matching this schema:").AppendLine(schema);
        var settings = string.IsNullOrWhiteSpace(model) ? null : new WorkerSettings(model);
        var turn = await client.RunTurnAsync(
            RealPath.Resolve(repoPath), sb.ToString(), readOnly: true, settings,
            _ => ValueTask.CompletedTask, timeout, ct).ConfigureAwait(false);
        return turn.Completed && !turn.TimedOut && !turn.Cancelled ? (turn.FinalMessage, turn.Tokens) : (null, turn.Tokens);
    }

    private static async Task<(string? Raw, TokenUsage? Tokens)> RunCodexAsync(
        string exe, string repoPath, string prompt, string schema, string? model, TimeSpan timeout, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var schemaPath = Path.Combine(Path.GetTempPath(), $"capataz-critic-schema-{id}.json");
        var outputPath = Path.Combine(Path.GetTempPath(), $"capataz-critic-out-{id}.json");
        try
        {
            await File.WriteAllTextAsync(schemaPath, schema, ct).ConfigureAwait(false);
            var repo = RealPath.Resolve(repoPath);
            var args = new List<string>
            {
                "exec", "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral",
                "--output-schema", schemaPath, "-o", outputPath, "-C", repo,
            };
            if (!string.IsNullOrWhiteSpace(model)) { args.Add("-m"); args.Add(model); }
            args.Add("-");

            var acc = new CodexRunAccumulator();
            var result = await ProcessRunner.RunAsync(
                new ProcessSpec { FileName = exe, Arguments = args, WorkingDirectory = repo, StandardInput = prompt },
                line => { if (line.Stream == OutputStream.StdOut) acc.Add(line.Text); return ValueTask.CompletedTask; },
                timeout, ct).ConfigureAwait(false);

            if (result.TimedOut || result.Cancelled || result.ExitCode != 0)
                return (null, acc.Usage);
            return (File.Exists(outputPath)
                ? await File.ReadAllTextAsync(outputPath, ct).ConfigureAwait(false)
                : acc.FinalMessage, acc.Usage);
        }
        finally
        {
            try { File.Delete(schemaPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(outputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<(string? Raw, TokenUsage? Tokens, decimal? Cost)> RunClaudeAsync(
        string exe, string repoPath, string prompt, string schema, string? model, TimeSpan timeout, CancellationToken ct)
    {
        var args = new List<string> { "-p", "--output-format", "json", "--json-schema", schema, "--tools", "", "--safe-mode", "--no-session-persistence" };
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }

        var stdout = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = RealPath.Resolve(repoPath),
                StandardInput = prompt,
                Environment = ClaudeEnvironment.Overrides(stablePrefix: true),
            },
            line => { if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text); return ValueTask.CompletedTask; },
            timeout, ct).ConfigureAwait(false);

        if (result.TimedOut || result.Cancelled || result.ExitCode != 0)
            return (null, null, null);
        var raw = stdout.ToString();
        var parsed = ClaudeWorker.Parse(raw);
        return (raw, parsed.Tokens, parsed.CostUsd);
    }

    private static async Task<(string? Raw, TokenUsage? Tokens, decimal? Cost)> RunDshAsync(
        string exe, string repoPath, string prompt, string schema, ModelPrice price, TimeSpan timeout, CancellationToken ct)
    {
        var sb = new StringBuilder(prompt);
        sb.AppendLine().AppendLine("Respond ONLY with a single JSON object matching this schema:").AppendLine(schema);
        var acc = new DshRunAccumulator(price);
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = exe,
                Arguments = ["--profile", "headless", "--json", "--permission-mode", "read-only", "--approval-policy", "never", "-"],
                WorkingDirectory = RealPath.Resolve(repoPath),
                StandardInput = sb.ToString(),
            },
            line => { if (line.Stream == OutputStream.StdOut) acc.Add(line.Text, DateTimeOffset.UtcNow); return ValueTask.CompletedTask; },
            timeout, ct).ConfigureAwait(false);

        return result.TimedOut || result.Cancelled || (result.ExitCode != 0 && !acc.FinalSeen)
            ? (null, acc.Usage, acc.EstimatedCostUsd)
            : (acc.FinalMessage, acc.Usage, acc.EstimatedCostUsd);
    }
}
