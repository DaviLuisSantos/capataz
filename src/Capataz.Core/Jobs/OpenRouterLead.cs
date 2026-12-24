using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Plans via OpenRouter (<see cref="IOpenRouterClient"/>) using the configured free/fallback models and strict JSON
/// schema output. It never edits the repository.
/// </summary>
public sealed class OpenRouterLead(IOpenRouterClient openRouter, IOptions<CapatazOptions> options) : ILead
{
    public string Name => "openrouter";

    public bool IsAvailable => openRouter.IsEnabled;

    public string? ConfiguredModel(CapatazOptions root) => root.OpenRouter.Models.FirstOrDefault();

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var o = options.Value;
        if (!openRouter.IsEnabled)
        {
            return new LeadResult(
                null,
                "OpenRouter API is not available (enable Capataz:OpenRouter:Enabled and set OPENROUTER_API_KEY).",
                new LeadUsage(null, 0m, 0, openRouter.Model, false, null, Name));
        }

        var prompt = LeadPrompt.Build(request with { NoTools = true });
        var schema = PlanSchema.ForStrict(request.AllowedWorkers);
        var timeout = TimeSpan.FromSeconds(Math.Max(5, o.Lead.TimeoutSeconds));
        var requestedModel = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        // With StreamPlan the plan is read while the model writes it, so root subtasks start before it ends.
        Func<string, ValueTask>? onDelta = o.Lead.StreamPlan && request.OnLine is { } onLine
            ? piece => onLine(PlanStreamParser.DeltaLine(piece))
            : null;
        var resp = await openRouter.ChatAsync(prompt, schema, timeout, ct, model: requestedModel, onDelta: onDelta)
            .ConfigureAwait(false);

        var usage = new LeadUsage(resp.Tokens, 0m, resp.DurationMs, resp.Model ?? openRouter.Model, false, null, Name);
        if (ct.IsCancellationRequested)
            return new LeadResult(null, "Lead was cancelled.", usage);
        if (string.IsNullOrWhiteSpace(resp.Content))
            return new LeadResult(null, resp.Error ?? "OpenRouter lead wrote no plan.", usage);

        return LeadPlanParser.FromJson(JsonText.Extract(resp.Content), usage, blind: true);
    }
}
