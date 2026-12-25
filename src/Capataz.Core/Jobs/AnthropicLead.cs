using Capataz.Core.Completions;
using Capataz.Core.Events;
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
        var result = await api.CompleteAsync(
            new TextCompletionRequest(
                LeadPrompt.Build(request with { NoTools = true }), PlanSchema.ForStrict(request.AllowedWorkers),
                TimeSpan.FromSeconds(Math.Max(5, options.Lead.TimeoutSeconds)),
                Model: WorkerValues.Clean(request.Model) ?? options.Anthropic.Model, Effort: request.Effort),
            ct).ConfigureAwait(false);
        var usage = new LeadUsage(result.Usage, result.CostUsd ?? 0m, result.DurationMs, result.Model ?? options.Anthropic.Model, false, null, Name);
        if (ct.IsCancellationRequested)
            return new LeadResult(null, "Lead was cancelled.", usage);
        return result is { Success: true, Json: { } json }
            ? LeadPlanParser.FromJson(json, usage, blind: true)
            : new LeadResult(null, result.Error ?? "The Anthropic lead wrote no plan.", usage);
    }
}
