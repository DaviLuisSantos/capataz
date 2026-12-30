using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Plans via Google Gemini REST API (<see cref="IGeminiClient"/>) using the repository map, optional explorer
/// context/excerpts, strict JSON schema output and optional Google Search grounding. It never edits the repository.
/// </summary>
/// <param name="reserve">
/// Resolves a lead by provider name, to tell whether <c>Lead:Fallback</c> can really take over; null trusts the setting.
/// </param>
public sealed class GeminiLead(IGeminiClient gemini, IOptions<CapatazOptions> options, Func<string, ILead?>? reserve = null) : ILead
{
    public string Name => "gemini";

    public bool IsAvailable => gemini.IsAvailable;

    public bool CanStart => IsAvailable;

    public string? ConfiguredModel(CapatazOptions root) =>
        string.IsNullOrWhiteSpace(root.Lead.GeminiModel) ? root.Gemini.Model : root.Lead.GeminiModel;

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var o = options.Value;
        var model = ResolveModel(request.Model, o);
        if (!gemini.IsAvailable)
        {
            var varName = string.IsNullOrWhiteSpace(o.Gemini.ApiKeyVariable)
                ? "GEMINI_API_KEY"
                : o.Gemini.ApiKeyVariable.Trim();
            return new LeadResult(
                null,
                $"Gemini API is not available (enable Capataz:Gemini:Enabled and set environment variable '{varName}').",
                new LeadUsage(null, 0m, 0, model, false, null, Name));
        }

        var prompt = LeadPrompt.Build(request with { NoTools = true });
        var schema = PlanSchema.ForStrict(request.AllowedWorkers);
        var handsOver = o.Gemini.FreeTierOnly && HasReserve(o.Lead.Fallback);
        // Without the main model the light one still plans a small task well and in seconds. For anything else (or an
        // unknown complexity) its plans are too vague for the cheap workers: another full model or a stronger reserve lead takes it.
        var simple = request.Complexity?.Trim().ToLowerInvariant() is Complexities.Trivial or Complexities.Simple;
        if (handsOver && !simple)
            model = ResolveModel(null, o); // not a lighter one the route picked
        IReadOnlyList<string>? failover = !handsOver ? null : simple ? [gemini.RouterModel] : [];
        var seconds = o.Lead.TimeoutSeconds;
        if (handsOver && o.Lead.GeminiFreeTimeoutSeconds > 0)
            seconds = Math.Min(seconds, o.Lead.GeminiFreeTimeoutSeconds);
        var timeout = TimeSpan.FromSeconds(Math.Max(5, seconds));
        // With StreamPlan the plan is read while the model writes it, so root subtasks start before it ends.
        Func<string, ValueTask>? onDelta = o.Lead.StreamPlan && request.OnLine is { } onLine
            ? piece => onLine(PlanStreamParser.DeltaLine(piece))
            : null;
        Task<GeminiResponse> AskAsync(bool search) => gemini.GenerateAsync(
            prompt, schema, timeout, ct, model: model, googleSearch: search, failover: failover, onDelta: onDelta);
        var resp = await AskAsync(o.Lead.GeminiGoogleSearch).ConfigureAwait(false);
        // The search has a quota of its own, which a free key does not have: the plan does without it.
        if (o.Lead.GeminiGoogleSearch && o.Gemini.FreeTierOnly && string.IsNullOrWhiteSpace(resp.Content)
            && (resp.RateLimited || resp.DailyQuotaExhausted) && !ct.IsCancellationRequested)
            resp = await AskAsync(false).ConfigureAwait(false);

        // Each free model has an allowance of its own. Without the main one's, or with it down, the next full model plans before the reserve lead is
        // asked: its plan comes in seconds, or a refusal does. A reserve that is free too is no better than the light model and takes
        // minutes, so before that one the light model tries as well.
        var mainOut = handsOver && !simple && string.IsNullOrWhiteSpace(resp.Content)
            && (resp.RateLimited || resp.DailyQuotaExhausted || resp.ModelUnavailable);
        var others = FullModels(o).Concat(ReserveIsFree(o) ? [gemini.RouterModel] : [])
            .Where(m => !string.Equals(m, model, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mainOut && !ct.IsCancellationRequested && others is [var second, .. var rest])
            resp = await gemini.GenerateAsync(
                prompt, schema, timeout, ct, model: second, failover: rest, onDelta: onDelta).ConfigureAwait(false);

        var usage = new LeadUsage(resp.Tokens, resp.CostUsd ?? 0m, resp.DurationMs, resp.Model ?? model, false, null, Name);
        if (ct.IsCancellationRequested)
            return new LeadResult(null, "Lead was cancelled.", usage);
        if (string.IsNullOrWhiteSpace(resp.Content))
            return new LeadResult(null, resp.Error ?? "Gemini lead wrote no plan.", usage,
                ModelOnly: mainOut || failover is { Count: 0 } && (resp.RateLimited || resp.DailyQuotaExhausted || resp.ModelUnavailable));

        return LeadPlanParser.FromJson(JsonText.Extract(resp.Content), usage, blind: true);
    }

    private static bool ReserveIsFree(CapatazOptions o) =>
        string.Equals(o.Lead.Fallback?.Trim(), "openrouter", StringComparison.OrdinalIgnoreCase)
        && o.OpenRouter.Models.All(OpenRouterLimits.IsFreeModel);

    /// <summary>The free models that plan anything: not the light one of the router, nor Gemma.</summary>
    private IEnumerable<string> FullModels(CapatazOptions o) => o.Gemini.FreeModels
        .Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim())
        .Where(m => !m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase) && !m.Contains("lite", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(m, gemini.RouterModel, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Is there a reserve lead to hand the plan to? A fallback that is turned off (or is Gemini itself) is none: then the
    /// light model and the full timeout are all that is left.
    /// </summary>
    private bool HasReserve(string? fallback)
    {
        if (string.IsNullOrWhiteSpace(fallback))
            return false;
        if (reserve is null)
            return true;
        var name = fallback.Trim();
        return !string.Equals(name, Name, StringComparison.OrdinalIgnoreCase) && reserve(name) is { IsAvailable: true };
    }

    private string ResolveModel(string? requested, CapatazOptions o)
    {
        if (!string.IsNullOrWhiteSpace(requested)
            && requested.Trim().StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
            return requested.Trim();
        if (!string.IsNullOrWhiteSpace(o.Lead.GeminiModel))
            return o.Lead.GeminiModel.Trim();
        return gemini.DefaultModel;
    }
}
