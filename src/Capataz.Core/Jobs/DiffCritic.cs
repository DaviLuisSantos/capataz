using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Capataz.Core.Budget;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <param name="OnNoReview">Told why there is no review, once, with the reason of each provider, for the job's log.</param>
/// <param name="PassedChecks">The stages of the kind (types, geometry...) this very commit passed.</param>
public sealed record CriticRequest(
    string RepoPath,
    string Prompt,
    string Diff,
    string ExecutedWorker,
    string? Branch = null,
    IReadOnlyList<string>? ModifiedTests = null,
    Action<string>? OnNoReview = null,
    IReadOnlyList<string>? PassedChecks = null);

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
    ILogger<DiffCritic> logger,
    TimeProvider time,
    IWorkerHealth health,
    IBudgetGuard budget,
    ProcessSlots slots,
    IGeminiClient gemini,
    IRouteSelector selector,
    IRouteShadowSink shadowSink,
    IWorkerCatalog catalog,
    TextCompletionRegistry completions) : IDiffCritic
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
        using var role = FreeCallScope.EnterRole(FreeCallRoles.Review);
        var o = options.Value;
        var critic = o.Critic;
        var provider = ChooseProvider(request.ExecutedWorker, critic, w => FamilyOf(w, o));
        if (string.IsNullOrWhiteSpace(request.Diff))
            return new CriticReview(true, "Nenhuma alteração para revisar.", [], provider, 0);
        if (string.IsNullOrWhiteSpace(FilterDiff(request.Diff, out var omitted)) && omitted.Count > 0)
            return new CriticReview(true, "Só lockfiles e arquivos gerados: nada para revisar.", [], provider, 0);

        provider = await ApplyRouteSelectorAsync(request, o, provider, ct).ConfigureAwait(false);

        // Each provider that gives no review says why; the request is only told when nobody reviewed.
        var reasons = new ConcurrentQueue<string>();
        var tell = request.OnNoReview;
        request = request with { OnNoReview = reasons.Enqueue };

        // A provider without its executable, with an open circuit or without budget would only fail: the other one reviews.
        var available = await FirstAvailableAsync(provider, critic, reasons.Enqueue, ct).ConfigureAwait(false);
        if (available is null)
            return NoReview();
        provider = available;

        var completion = completions.Find(provider);
        var prompts = BuildPrompts(request, critic.MaxDiffChars, out var unreviewed);
        var started = _time.GetTimestamp();
        // The first part goes alone, as a probe: when the provider is out, the others would fail the same way.
        var probe = await ReviewPartAsync(request, provider, completion, prompts[0].Prompt, critic, ct).ConfigureAwait(false);
        if (probe is null && await ReplacementAsync(request, provider, critic, ct).ConfigureAwait(false) is { } replacement)
        {
            (provider, completion) = (replacement, completions.Find(replacement));
            probe = await ReviewPartAsync(request, provider, completion, prompts[0].Prompt, critic, ct).ConfigureAwait(false);
        }
        if (probe is not { } first)
            return NoReview();

        using var gate = new SemaphoreSlim(PartsAtOnce(request, provider, completion, critic));
        // WhenAll keeps the order of the parts, whatever the order in which they are answered.
        var later = await Task.WhenAll(prompts.Skip(1).Select(async p =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return (Review: await ReviewPartAsync(request, provider, completion, p.Prompt, critic, ct).ConfigureAwait(false), p.Files);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        List<CriticReview> parts = [first, .. later.Select(l => l.Review).OfType<CriticReview>()];
        unreviewed = [.. unreviewed, .. later.Where(l => l.Review is null).SelectMany(l => l.Files)];
        return Merge(parts, unreviewed, provider, (long)_time.GetElapsedTime(started).TotalMilliseconds);

        CriticReview? NoReview()
        {
            // The expired login goes alone: it is what the user can fix, and the interfaces know that text.
            var why = reasons.Contains(WorkerFailures.ClaudeLoginExpired) ? WorkerFailures.ClaudeLoginExpired : string.Join("; ", reasons.Distinct());
            logger?.LogInformation("DiffCritic gave no review: {Reason}.", why);
            if (why.Length > 0)
                tell?.Invoke(why);
            return null;
        }
    }

    /// <summary>
    /// The other configured reviewer, for when <paramref name="provider"/> was called and gave no review; null when there is none
    /// that can run or it was already called beside the first one.
    /// </summary>
    private async Task<string?> ReplacementAsync(CriticRequest request, string provider, CriticOptions critic, CancellationToken ct)
    {
        var other = new[] { critic.Provider, critic.FallbackProvider }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .FirstOrDefault(p => p != provider.Trim().ToLowerInvariant());
        if (other is null || (options.Value.Hedge.Enabled && Reserves(request, provider, critic).Contains(other)))
            return null;
        return await CanRunAsync(other, request.OnNoReview, ct).ConfigureAwait(false) ? other : null;
    }

    /// <summary>
    /// The review of one part of the diff: by the provider or, when it is slow or fails, by a reserve called beside it
    /// (<see cref="HedgeOptions"/>). Null when no call gave a review.
    /// </summary>
    private async Task<CriticReview?> ReviewPartAsync(
        CriticRequest request, string provider, ITextCompletion? completion, string prompt, CriticOptions critic, CancellationToken ct)
    {
        // Waited for before the hedge: a queue for the slot says nothing about the speed of the provider.
        var slot = await AcquireSlotAsync(completion, ct).ConfigureAwait(false);
        List<Func<CancellationToken, Task<CriticReview?>>> attempts =
        [
            async token =>
            {
                using (slot)
                    return await CallPartAsync(request, provider, completion, prompt, critic, token).ConfigureAwait(false);
            },
        ];
        var hedge = options.Value.Hedge;
        if (hedge.Enabled)
        {
            attempts.AddRange(Reserves(request, provider, critic).Select(reserve => (Func<CancellationToken, Task<CriticReview?>>)(async token =>
            {
                if (!await CanRunAsync(reserve, request.OnNoReview, token).ConfigureAwait(false))
                    return null;
                var reserveCompletion = completions.Find(reserve);
                using var lease = await AcquireSlotAsync(reserveCompletion, token).ConfigureAwait(false);
                return await CallPartAsync(request, reserve, reserveCompletion, prompt, critic, token).ConfigureAwait(false);
            })));
        }
        return await Hedge.RunAsync(attempts, Hedge.DelayOf(hedge), review => review is not null, _time, ct).ConfigureAwait(false);
    }

    /// <summary>The slot of a call that runs a process here; null for an HTTP provider, which holds no memory to ration.</summary>
    private async Task<IDisposable?> AcquireSlotAsync(ITextCompletion? completion, CancellationToken ct) =>
        slots is null || completion is not { UsesProcess: true } ? null : await slots.AcquireAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// How many parts are reviewed at once. When the provider and its reserve both run processes, one slot is left free:
    /// with every slot held by a slow first call, no reserve could start beside it.
    /// </summary>
    private int PartsAtOnce(CriticRequest request, string provider, ITextCompletion? completion, CriticOptions critic)
    {
        var parts = Math.Max(1, critic.MaxParallelParts);
        if (slots is not { Limit: > 0 and var limit } || !options.Value.Hedge.Enabled || completion is not { UsesProcess: true }
            || !Reserves(request, provider, critic).Any(r => completions.Find(r) is { UsesProcess: true }))
            return parts;
        return Math.Clamp(limit - 1, 1, parts);
    }

    /// <summary>
    /// The other configured reviewers, in order, that may run beside <paramref name="provider"/>: a paid one only beside
    /// another paid one, and never one of the family that wrote the change, which speed alone does not justify.
    /// </summary>
    private IEnumerable<string> Reserves(CriticRequest request, string provider, CriticOptions critic)
    {
        var author = FamilyOf(request.ExecutedWorker, options.Value);
        return new[] { critic.Provider, critic.FallbackProvider }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .Distinct()
            .Where(p => !string.Equals(p, provider, StringComparison.OrdinalIgnoreCase)
                && (Hedge.IsPaid(provider, options.Value) || !Hedge.IsPaid(p, options.Value))
                && !string.Equals(FamilyOf(p, options.Value), author, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>One call to one provider with one part of the diff; null when it did not run, failed or answered nonsense.</summary>
    private async Task<CriticReview?> CallPartAsync(
        CriticRequest request, string provider, ITextCompletion? completion, string prompt, CriticOptions critic, CancellationToken ct)
    {
        // The model and the executable of the configuration belong to the configured provider.
        var configured = IsConfigured(provider, critic);
        var started = _time.GetTimestamp();
        try
        {
            var result = completion is null
                ? null
                : await completion.CompleteAsync(
                    CompletionRequest(provider, request.RepoPath, prompt, ReviewSchema, configured ? critic.Model : null,
                        configured ? critic.Executable : null, request.Diff.Length), ct)
                    .ConfigureAwait(false);
            // A cancelled CLI comes back as a failed call, which is not a failure of the provider.
            ct.ThrowIfCancellationRequested();
            if (result is null || result.NotRun)
            {
                logger?.LogInformation("DiffCritic skipped: provider '{Provider}' did not run ({Reason}).", provider, result?.Error ?? "not registered");
                request.OnNoReview?.Invoke($"{provider}: {result?.Error ?? "not registered"}");
                return null;
            }

            var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
            if (string.IsNullOrWhiteSpace(result.Raw))
            {
                // Provider ran without a usable answer (non-zero exit, timeout or empty output).
                var signedOut = result.Error == WorkerFailures.ClaudeLoginExpired;
                SafeHealth(h => h.RecordFailure(provider, signedOut ? $"critic: {result.Error}" : "critic: no response from provider"));
                request.OnNoReview?.Invoke(signedOut ? WorkerFailures.ClaudeLoginExpired : $"{provider}: {result.Error ?? "no response from provider"}");
                return null;
            }
            // A valid response from the provider; a bad parse below is not the provider's fault.
            SafeHealth(h => h.RecordSuccess(provider));
            var review = ParseReview(result.Raw, provider, elapsed);
            if (review is null)
                request.OnNoReview?.Invoke($"{provider}: the answer is not a review");
            return review is not null && (result.Usage is not null || result.CostUsd is not null)
                ? review with { Tokens = result.Usage, CostUsd = result.CostUsd }
                : review;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "DiffCritic ({Provider}) failed; continuing without review findings.", provider);
            var failedProvider = provider;
            SafeHealth(h => h.RecordFailure(failedProvider, $"critic: {ex.Message}"));
            request.OnNoReview?.Invoke($"{provider}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The read-only call of the critic on one provider: the model, the reasoning level and the executable the
    /// configuration gives it. <paramref name="executable"/> replaces the configured one of a CLI. Without a
    /// <paramref name="model"/>, the Anthropic API gets the tier for the size of the whole diff, and so do claude, codex,
    /// dsh and gemini when there is a diff and the automatic choice is on; gemini only while its critic model is not
    /// configured to another one, and always with its own critic effort.
    /// </summary>
    /// <param name="diffChars">Size of the whole diff under review; null when the call reviews none.</param>
    private TextCompletionRequest CompletionRequest(
        string provider, string repoPath, string prompt, string schema, string? model, string? executable, int? diffChars = null)
    {
        var o = options.Value;
        provider = provider.ToLowerInvariant();
        var tiered = provider switch
        {
            AnthropicOptions.ProviderName => true,
            "gemini" => diffChars is not null && ModelTiers.IsAutoEnabled(provider, o)
                && WorkerValues.Clean(o.Gemini.CriticModel) is null,
            "claude" or "codex" or "dsh" => diffChars is not null && ModelTiers.IsAutoEnabled(provider, o),
            _ => false,
        };
        var tier = tiered && string.IsNullOrWhiteSpace(model)
            ? ModelTiers.Pick(provider, ModelTaskKind.Review, null, 1, o, diffChars)
            : null;
        var chosen = provider switch
        {
            "claude" => tier?.Model ?? model ?? o.Lead.Model,
            "gemini" => string.IsNullOrWhiteSpace(model) ? tier?.Model ?? gemini?.CriticModel : model.Trim(),
            "openrouter" => string.IsNullOrWhiteSpace(o.OpenRouter.CriticModel) ? null : o.OpenRouter.CriticModel.Trim(),
            _ => tier?.Model ?? model,
        };
        return new TextCompletionRequest(
            prompt, schema, TimeSpan.FromSeconds(Math.Max(5, o.Critic.TimeoutSeconds)),
            Model: chosen, WorkingDirectory: repoPath, Executable: string.IsNullOrWhiteSpace(executable) ? null : executable,
            Effort: provider == "gemini" ? gemini?.CriticEffort : tier?.Effort, StablePrefix: true);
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
    /// The chosen provider when it can run; otherwise the other configured one that can. Null when none can, with
    /// <paramref name="refused"/> told why of each.
    /// </summary>
    private async Task<string?> FirstAvailableAsync(string chosen, CriticOptions critic, Action<string> refused, CancellationToken ct)
    {
        var executedAside = new[] { chosen, critic.Provider, critic.FallbackProvider }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .Distinct();
        foreach (var candidate in executedAside)
            if (await CanRunAsync(candidate, refused, ct).ConfigureAwait(false))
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

    /// <summary>Is it the provider the critic's model and executable are configured for?</summary>
    private static bool IsConfigured(string provider, CriticOptions critic) =>
        string.Equals(provider, string.IsNullOrWhiteSpace(critic.Provider) ? "codex" : critic.Provider.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<bool> CanRunAsync(string provider, Action<string>? refused, CancellationToken ct)
    {
        if (await RefusalAsync(provider, ct).ConfigureAwait(false) is not { } why)
            return true;
        refused?.Invoke(why == WorkerFailures.ClaudeLoginExpired ? why : $"{provider}: {why}");
        return false;
    }

    /// <summary>Why the provider cannot be called now; null when it can.</summary>
    private async Task<string?> RefusalAsync(string provider, CancellationToken ct)
    {
        if (!WorkerDefaults.IsEnabled(provider, options.Value))
            return "disabled";
        if (health is not null && CriticProviders.Paused(health, provider) is { } paused)
            return provider == "claude" && WorkerFailures.SaysLoginExpired(health.GetStatus(provider).LastFailureReason)
                ? WorkerFailures.ClaudeLoginExpired
                : paused;
        if (completions.Find(provider) is not { } completion)
            return "not registered";
        var critic = options.Value.Critic;
        if (completion.Unavailable(IsConfigured(provider, critic) ? critic.Executable : null) is { } missing)
            return missing;
        if (provider is "ollama" or "gemini" or "openrouter" || budget is null)
            return null;
        return await CriticProviders.BudgetAsync(budget, provider, "critic", logger, ct).ConfigureAwait(false)
            is { Action: BudgetAction.Refuse } decision ? decision.Reason ?? "out of budget" : null;
    }

    /// <summary>
    /// Runs <paramref name="prompt"/> read-only on one specific provider ("codex", "claude", "dsh" or "ollama") and
    /// returns the raw answer asked to match <paramref name="schema"/>. Null when the provider cannot run (circuit open,
    /// budget spent, executable missing), timed out or failed: it never throws.
    /// </summary>
    internal async Task<string?> RunReadOnlyAsync(
        string provider, string repoPath, string prompt, string schema, CancellationToken ct)
    {
        using var role = FreeCallScope.EnterRole(FreeCallRoles.Review);
        var critic = options.Value.Critic;
        provider = provider.Trim().ToLowerInvariant();
        try
        {
            if (!await CanRunAsync(provider, null, ct).ConfigureAwait(false))
                return null;

            var isCriticProvider = IsConfigured(provider, critic);
            if (completions.Find(provider) is not { } completion)
                return null;

            using var lease = await AcquireSlotAsync(completion, ct).ConfigureAwait(false);
            var result = await completion.CompleteAsync(
                CompletionRequest(provider, repoPath, prompt, schema, isCriticProvider ? critic.Model : null,
                    isCriticProvider ? critic.Executable : null), ct).ConfigureAwait(false);
            if (result.NotRun)
                logger?.LogInformation("Read-only run skipped: provider '{Provider}' did not run ({Reason}).", provider, result.Error);
            return result.Raw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Read-only run ({Provider}) failed.", provider);
            return null;
        }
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

    /// <summary>Calls to the critic per review, at most; files past them are named in a warning, never dropped in silence.</summary>
    private const int MaxParts = 8;

    /// <summary>The prompt of the first part of the review (the only one when the diff fits in <paramref name="maxDiffChars"/>).</summary>
    public static string BuildPrompt(CriticRequest request, int maxDiffChars) =>
        BuildPrompts(request, maxDiffChars, out _)[0].Prompt;

    /// <summary>
    /// One prompt per part of the diff, each with whole files up to <paramref name="maxDiffChars"/>. A large delivery used to
    /// be cut at that size and approved with most of its files unseen.
    /// </summary>
    /// <param name="unreviewed">Files that did not fit in <see cref="MaxParts"/> parts.</param>
    public static IReadOnlyList<(string Prompt, IReadOnlyList<string> Files)> BuildPrompts(
        CriticRequest request, int maxDiffChars, out IReadOnlyList<string> unreviewed)
    {
        var parts = SplitDiff(FilterDiff(request.Diff, out var omitted), maxDiffChars);
        var shown = parts.Take(MaxParts).ToList();
        var seen = shown.SelectMany(p => p.Files).ToHashSet(StringComparer.Ordinal);
        unreviewed = parts.Skip(MaxParts).SelectMany(p => p.Files).Where(f => !seen.Contains(f)).Distinct().ToList();
        var all = parts.SelectMany(p => p.Files).Distinct().ToList();
        return shown.Select((p, i) => (PartPrompt(request, p, i + 1, shown.Count, all, omitted), p.Files)).ToList();
    }

    private static string PartPrompt(
        CriticRequest request, DiffPart part, int number, int total, IReadOnlyList<string> allFiles, IReadOnlyList<string> omitted)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an independent senior code reviewer examining the git diff produced by a coding agent.");
        sb.AppendLine("Identify only real bugs, regressions, security issues, missing edge cases, or violated requirements.");
        sb.AppendLine("Set approved=false only if there is at least one 'blocking' finding.");
        sb.AppendLine("Go through the original request one requirement at a time, with its exact conditions (\"never\", \"every\", \"before X\", limits). A requirement the diff breaks or does only in part is a 'blocking' finding.");
        sb.AppendLine("Passing tests prove nothing here: the agent wrote them. Check first what they tend to miss: secrets and personal data in logs, events and error messages (under every field name and format they arrive in), checks that run after the data was already used, and how the changed parts connect (the new code is really called on every path, the same rule is applied in every place, configuration reaches where it is read).");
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
        if (request.PassedChecks is { Count: > 0 } passed)
        {
            sb.AppendLine("## Checks this commit passed");
            sb.AppendLine($"Capataz, not the agent, ran these on this very commit and they passed: {string.Join(", ", passed)}.");
            sb.AppendLine("What they prove is not a finding: with `types` in the list, for instance, the code compiles, so do not report a missing import, an unused one or a type error. Look for what they do not see.");
            if (passed.Contains("geometry"))
                sb.AppendLine("`geometry` measured the rendered frames: size, position, contrast, overlap and clipping of the text are right in this commit, and somebody else judges what the film looks like. A text that \"may\" be cut, leave the safe area or cover another is not a finding, and neither is the taste of a movement. A function of the frame (`interpolate`, `spring`, an easing) is movement that comes from the frame.");
            sb.AppendLine();
        }
        if (total > 1)
        {
            sb.AppendLine($"## Part {number} of {total}");
            sb.AppendLine("The diff is reviewed in parts and you see one of them. Do not report a requirement as missing when another file of the change may hold it. Files of the whole change:");
            foreach (var file in allFiles)
                sb.AppendLine($"- {file}");
            sb.AppendLine();
        }
        sb.AppendLine("## Diff");
        sb.AppendLine("```diff");
        if (omitted.Count > 0)
            sb.AppendLine($"[Not shown (lockfiles/generated files): {string.Join(", ", omitted)}]");
        sb.AppendLine(part.Text);
        sb.AppendLine("```");
        return sb.ToString();
    }

    private sealed record DiffPart(string Text, IReadOnlyList<string> Files);

    /// <summary>Packs the files of the diff, in order, in parts of up to <paramref name="max"/> characters; a larger file is cut between lines.</summary>
    private static List<DiffPart> SplitDiff(string diff, int max)
    {
        if (max <= 0 || diff.Length <= max)
            return [new DiffPart(diff, FilesOf(diff))];

        var parts = new List<DiffPart>();
        var text = new StringBuilder();
        var files = new List<string>();
        void Close()
        {
            if (text.Length > 0)
                parts.Add(new DiffPart(text.ToString().TrimEnd('\n'), [.. files]));
            text.Clear();
            files.Clear();
        }

        foreach (var section in Sections(diff))
        {
            var header = section[..section.IndexOf('\n')];
            var path = header.StartsWith("diff --git ", StringComparison.Ordinal) ? PathOf(header) : null;
            if (text.Length > 0 && text.Length + section.Length > max)
                Close();
            if (path is not null)
                files.Add(path);
            foreach (var line in section.TrimEnd('\n').Split('\n'))
            {
                if (text.Length > 0 && text.Length + line.Length + 1 > max)
                {
                    Close();
                    if (path is not null)
                    {
                        files.Add(path);
                        text.Append(header).Append(" (continued)\n");
                    }
                }
                text.Append(line).Append('\n');
            }
        }
        Close();
        return parts;
    }

    private static List<string> FilesOf(string diff) =>
        Sections(diff).Select(s => s[..s.IndexOf('\n')])
            .Where(h => h.StartsWith("diff --git ", StringComparison.Ordinal)).Select(PathOf).ToList();

    /// <summary>The diff cut at each "diff --git" header; every section ends with a line break.</summary>
    private static List<string> Sections(string diff)
    {
        var sections = new List<string>();
        var current = new StringBuilder();
        foreach (var line in diff.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal) && current.Length > 0)
            {
                sections.Add(current.ToString());
                current.Clear();
            }
            current.Append(line).Append('\n');
        }
        sections.Add(current.ToString());
        return sections;
    }

    /// <summary>One review out of the reviews of the parts: approved only when all are, with what was left unseen as a warning.</summary>
    private static CriticReview Merge(
        IReadOnlyList<CriticReview> parts, IReadOnlyList<string> unreviewed, string provider, long durationMs)
    {
        if (parts is [var only] && unreviewed.Count == 0)
            return only;

        var findings = parts.SelectMany(p => p.Findings).Distinct().ToList();
        if (unreviewed.Count > 0)
            findings.Add(new CriticFinding("warning", "", $"Arquivos fora da revisão (diff grande ou falha do revisor): {string.Join(", ", unreviewed.Distinct())}"));
        var tokens = parts.Select(p => p.Tokens).OfType<TokenUsage>().ToList();
        return new CriticReview(
            parts.All(p => p.Approved),
            string.Join("\n", parts.Select(p => p.Summary).Where(s => s.Length > 0)),
            findings,
            provider,
            durationMs,
            tokens.Count > 0 ? tokens.Aggregate((x, y) => x.Add(y)) : null,
            parts.Any(p => p.CostUsd is not null) ? parts.Sum(p => p.CostUsd ?? 0m) : null);
    }

    public static CriticReview? ParseReview(string raw, string provider, long durationMs)
    {
        try
        {
            var json = JsonText.Extract(raw);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                root = structured;
            else if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.String
                && resultEl.GetString() is { Length: > 0 } inner)
            {
                using var innerDoc = JsonDocument.Parse(JsonText.Extract(inner));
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
        return new CriticReview(approved, CriticAnswer.Text(root, "summary"),
            CriticAnswer.Findings(root, (item, severity, message) => new CriticFinding(severity, CriticAnswer.Text(item, "file"), message)),
            provider, durationMs);
    }
}
