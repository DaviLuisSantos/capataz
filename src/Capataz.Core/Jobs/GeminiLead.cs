using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Plans via Google Gemini REST API (<see cref="IGeminiClient"/>) using the repository map, optional explorer
/// context/excerpts, strict JSON schema output and optional Google Search grounding. It never edits the repository.
/// </summary>
public sealed class GeminiLead(IGeminiClient gemini, IOptions<CapatazOptions> options) : ILead
{
    public string Name => "gemini";

    public bool IsAvailable => gemini.IsAvailable;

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

        var prompt = LeadPrompt.Build(request);
        var schema = PlanSchema.ForStrict(request.AllowedWorkers);
        var seconds = o.Lead.TimeoutSeconds;
        if (o.Gemini.FreeTierOnly && o.Lead.GeminiFreeTimeoutSeconds > 0 && !string.IsNullOrWhiteSpace(o.Lead.Fallback))
            seconds = Math.Min(seconds, o.Lead.GeminiFreeTimeoutSeconds);
        var timeout = TimeSpan.FromSeconds(Math.Max(5, seconds));
        var resp = await gemini.GenerateAsync(
            prompt,
            schema,
            timeout,
            ct,
            model: model,
            googleSearch: o.Lead.GeminiGoogleSearch).ConfigureAwait(false);

        var usage = new LeadUsage(resp.Tokens, resp.CostUsd ?? 0m, resp.DurationMs, model, false, null, Name);
        if (ct.IsCancellationRequested)
            return new LeadResult(null, "Lead was cancelled.", usage);
        if (string.IsNullOrWhiteSpace(resp.Content))
            return new LeadResult(null, resp.Error ?? "Gemini lead wrote no plan.", usage);

        return LeadPlanParser.FromJson(DshLead.ExtractJson(resp.Content), usage);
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
