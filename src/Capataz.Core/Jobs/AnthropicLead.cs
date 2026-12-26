using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Plans through the Anthropic API, billed to the configured key. It never edits the repository.</summary>
public sealed class AnthropicLead(AnthropicCompletion api, CapatazOptions options) : ILead
{
    public string Name => AnthropicOptions.ProviderName;

    public bool IsAvailable => api.IsAvailable;

    public string? ConfiguredModel(CapatazOptions root) => root.Anthropic.Model;

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var noTools = request with { NoTools = true };
        var model = WorkerValues.Clean(request.Model)
            ?? ModelTiers.Pick(AnthropicOptions.ProviderName, ModelTaskKind.Plan, null, 1, options)?.Model
            ?? options.Anthropic.Model;
        // The rules and the repository map go apart, as the cached system prompt; an amendment has its own prompt, without them.
        var split = request.Amendment is null;
        var result = await api.CompleteAsync(
            new TextCompletionRequest(
                Prompt: split ? LeadPrompt.JobPart(noTools) : LeadPrompt.Build(noTools),
                JsonSchema: PlanSchema.ForStrict(request.AllowedWorkers),
                Timeout: TimeSpan.FromSeconds(Math.Max(5, options.Lead.TimeoutSeconds)),
                Model: model,
                Effort: request.Effort,
                StablePrefix: split,
                SystemPrompt: split ? LeadPrompt.StablePrefix(noTools) : null),
            ct).ConfigureAwait(false);
        var usage = new LeadUsage(result.Usage, result.CostUsd ?? 0m, result.DurationMs, result.Model ?? model, false, null, Name);
        if (ct.IsCancellationRequested)
            return new LeadResult(null, "Lead was cancelled.", usage);
        return result is { Success: true, Json: { } json }
            ? LeadPlanParser.FromJson(json, usage, blind: true)
            : new LeadResult(null, result.Error ?? "The Anthropic lead wrote no plan.", usage);
    }
}
