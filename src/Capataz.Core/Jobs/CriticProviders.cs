using Capataz.Core.Budget;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Jobs;

/// <summary>What a critic read from its configuration.</summary>
/// <param name="Accepts">Whether a registered provider can do this review.</param>
/// <param name="NoProvider">Why there is no review when no provider is left to ask.</param>
internal sealed record CriticSettings(bool Enabled, string Provider, string FallbackProvider, string Model,
    Func<ITextCompletion, bool> Accepts, string NoProvider);

/// <summary>
/// The call of a critic that reviews a delivery: the first configured provider that can serve is asked and, when it fails or
/// answers nonsense, the other one. A provider with an open circuit or without budget is not asked. With no answer the review
/// is skipped, with the reason of each.
/// </summary>
/// <param name="name">The critic, in a sentence ("visual critic").</param>
internal sealed class CriticProviders(string name, TextCompletionRegistry completions, Func<CriticSettings> settings,
    Func<CapatazOptions> options, ILogger logger, IWorkerHealth health, IBudgetGuard budget)
{
    /// <summary>
    /// The one a review asks first, as far as it is known without reading the budget. With every circuit open it is still the
    /// configured one: the review then says why nobody was asked.
    /// </summary>
    public (string Provider, string? Model)? Choose()
    {
        var candidates = Candidates();
        if (candidates.Count == 0)
            return null;
        var healthy = candidates.FindIndex(c => health.IsAvailable(c.Provider));
        // The configured model belongs to the provider configured first.
        return healthy <= 0 ? candidates[0] : (candidates[healthy].Provider, null);
    }

    private List<(string Provider, string? Model)> Candidates()
    {
        var o = settings();
        if (!o.Enabled)
            return [];
        return new[] { o.Provider, o.FallbackProvider }
            .Where(provider => !string.IsNullOrWhiteSpace(provider))
            .Select(provider => provider.Trim().ToLowerInvariant())
            .Distinct()
            .Where(provider => completions.Find(provider) is { IsAvailable: true } completion && o.Accepts(completion))
            .Select(provider => (provider, string.IsNullOrWhiteSpace(o.Model) ? null : o.Model.Trim()))
            .ToList();
    }

    /// <param name="build">Makes the request of one call; its model is filled in here.</param>
    /// <param name="read">Reads the review in an answer: the JSON, the provider and the whole result; null when it is not one.</param>
    public async Task<CriticVerdict> ReviewAsync(Func<TextCompletionRequest> build,
        Func<string, string, TextCompletionResult, CriticReview?> read, CancellationToken ct)
    {
        using var role = FreeCallScope.EnterRole(FreeCallRoles.Review);
        var candidates = Candidates();
        CriticVerdict? first = null;
        var unused = new List<CriticCall>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var (provider, model) = candidates[i];
            // The configured model belongs to the provider asked first.
            var verdict = await RefusalAsync(provider, ct).ConfigureAwait(false) is { } refusal
                ? Skip(provider, null, refusal)
                : await AskAsync(completions.Find(provider)!, provider, i == 0 ? model : null, build, read, ct).ConfigureAwait(false);
            unused.AddRange(verdict.Unused ?? []);
            if (verdict.Review is not null)
                return verdict with { Unused = Paid() };
            first = first is null ? verdict : first with { Skipped = $"{first.Provider}: {first.Skipped}; {provider}: {verdict.Skipped}" };
        }
        return (first ?? new CriticVerdict(null, null, null, settings().NoProvider)) with { Unused = Paid() };

        IReadOnlyList<CriticCall>? Paid() => unused.Count > 0 ? unused : null;
    }

    /// <summary>Why the provider is not to be called now; null when it may be.</summary>
    private async Task<string?> RefusalAsync(string provider, CancellationToken ct)
    {
        if (Paused(health, provider) is { } paused)
            return paused;
        // While they are kept on free models these spend no budget.
        if (provider is "gemini" or "openrouter" or "ollama" && !Hedge.IsPaid(provider, options()))
            return null;
        return await BudgetAsync(budget, provider, name, logger, ct).ConfigureAwait(false) is { Action: BudgetAction.Refuse } decision
            ? decision.Reason ?? "out of budget"
            : null;
    }

    /// <summary>Why the circuit of the provider refuses a call; null when it is closed.</summary>
    internal static string? Paused(IWorkerHealth health, string provider) =>
        health.IsAvailable(provider) ? null
        : health.GetStatus(provider).LastFailureReason is { Length: > 0 } last ? $"paused after failures ({last})"
        : "paused after failures";

    /// <summary>What the budget says of a call to the provider; null when it cannot be read, which stops nobody.</summary>
    internal static async Task<BudgetDecision?> BudgetAsync(IBudgetGuard budget, string provider, string critic, ILogger? logger, CancellationToken ct)
    {
        try
        {
            return provider == "claude"
                ? await budget.CheckClaudeCallAsync(null, false, ct).ConfigureAwait(false)
                : await budget.CheckWorkerAsync(provider, [provider], null, null, false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "The {Critic} could not read the budget for {Provider}", critic, provider);
            return null;
        }
    }

    private async Task<CriticVerdict> AskAsync(ITextCompletion completion, string provider, string? model,
        Func<TextCompletionRequest> build, Func<string, string, TextCompletionResult, CriticReview?> read, CancellationToken ct)
    {
        try
        {
            var result = await completion.CompleteAsync(build() with { Model = model }, ct).ConfigureAwait(false);
            // A cancelled CLI comes back as a failed call, which is not a skipped review.
            ct.ThrowIfCancellationRequested();

            var answered = result.Model ?? model;
            // An answer that is not a review is not the provider's fault.
            if (result.Success)
                SafeHealth(h => h.RecordSuccess(provider));
            else if (!result.NotRun)
                SafeHealth(h => h.RecordFailure(provider, $"{name}: {result.Error ?? "no response from provider"}"));
            if (!result.Success || (result.Json ?? result.Raw) is not { } json)
                return Unusable(result.Error ?? $"the {name} gave no answer");

            return read(json, provider, result) is { } review
                ? new CriticVerdict(review, provider, answered, null)
                : Unusable($"the {name}'s answer is not a review");

            CriticVerdict Unusable(string reason) => Skip(provider, answered, reason) with
            {
                Unused = result.Usage is null && result.CostUsd is null
                    ? null
                    : [new CriticCall(provider, answered, result.DurationMs, result.Usage, result.CostUsd)],
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The {Critic} ({Provider}) failed.", name, provider);
            SafeHealth(h => h.RecordFailure(provider, $"{name}: {ex.Message}"));
            return Skip(provider, model, ex.Message);
        }
    }

    private void SafeHealth(Action<IWorkerHealth> action)
    {
        try { action(health); }
        catch (Exception ex) { logger.LogDebug(ex, "The {Critic} could not record provider health.", name); }
    }

    private CriticVerdict Skip(string provider, string? model, string reason)
    {
        logger.LogInformation("The {Critic} was skipped on '{Provider}': {Reason}.", name, provider, reason);
        return new CriticVerdict(null, provider, model, reason);
    }
}
