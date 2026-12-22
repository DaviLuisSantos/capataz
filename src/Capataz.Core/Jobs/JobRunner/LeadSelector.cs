using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Picks the lead of each planning attempt, moving to another one when a lead fails on its provider.</summary>
internal sealed class LeadSelector(
    ILead lead, ILead? fallbackLead, Func<string, ILead?>? resolveLead, IModelPolicy policy, IBudgetGuard? budget, IWorkerHealth? health,
    IOptions<CapatazOptions> options)
{
    /// <summary>The configured lead, whose plans are the ones that may be reused.</summary>
    internal ILead Configured => lead;

    /// <summary>The lead and the model of an attempt, as the policy routes it; no lead when the policy stops the job.</summary>
    /// <param name="failedLeads">The leads that already failed on their provider in this job.</param>
    /// <param name="rejected">The leads whose plan was invalid, see <see cref="RejectAsync"/>.</param>
    internal async Task<LeadChoice> ChooseAsync(
        string jobId, JobCreated job, int attempt, HashSet<string> failedLeads, HashSet<string> rejected, CancellationToken ct)
    {
        var tier = ComplexityTier(options.Value, lead.Name, job.Decision?.Complexity);
        var choice = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, jobId, null, attempt, 0, lead.Name, tier?.Model, tier?.Effort,
                fallbackLead is null ? [] : [fallbackLead.Name], job.ForceClaude, RouteReasons.Plan,
                EscalatedFromDirect: !string.IsNullOrWhiteSpace(job.PriorFailure), Complexity: job.Decision?.Complexity),
            ct).ConfigureAwait(false);
        if (!choice.Proceed)
            return new LeadChoice(null, null, choice);

        var active = choice.Route.Reason == RouteReasons.LeadFallback ? fallbackLead!
            : string.Equals(choice.Route.Worker, lead.Name, StringComparison.OrdinalIgnoreCase) ? lead
            : string.Equals(choice.Route.Worker, fallbackLead?.Name, StringComparison.OrdinalIgnoreCase) ? fallbackLead!
            : resolveLead?.Invoke(choice.Route.Worker) ?? lead;
        if (!active.CanStart && fallbackLead is not null
            && !ReservedWorkers.Blocks(fallbackLead.Name, options.Value, job.Decision?.Complexity, job.ForceClaude)
            && await ReserveLeadAllowedAsync(jobId, job.ForceClaude, ct).ConfigureAwait(false))
            active = fallbackLead;

        // A lead that failed on the provider (quota, rate limit, auth, infrastructure), wrote an invalid plan or whose circuit
        // is open does not get the next attempt: the reserve lead takes it, with a model of its own.
        var planModel = choice.Route.Model;
        var excluded = Union(failedLeads, rejected);
        if ((excluded.Contains(active.Name) || health?.IsAvailable(active.Name) == false)
            && await NextLeadAsync(jobId, job.ForceClaude, job.Decision?.Complexity, excluded, active.Name, ct).ConfigureAwait(false) is { } next)
        {
            active = next;
            planModel = null;
        }

        return new LeadChoice(active, planModel, choice);
    }

    /// <summary>
    /// Records in the health of <paramref name="active"/> and in <paramref name="failedLeads"/> how its attempt went. True
    /// when the attempt does not count: a provider that is down says nothing about the request, so it does not use up one of
    /// the planning attempts while another lead is left.
    /// </summary>
    internal async Task<bool> RecordAsync(
        string jobId, JobCreated job, ILead active, LeadResult result, HashSet<string> failedLeads, CancellationToken ct)
    {
        if (result.Plan is not null)
        {
            health?.RecordSuccess(active.Name);
            failedLeads.Remove(active.Name);
            return false;
        }
        if (!result.ModelOnly && !IsProviderFailure(result.Error))
            return false;

        failedLeads.Add(active.Name);
        if (!result.ModelOnly)
            health?.RecordFailure(active.Name, result.Error!);
        return await NextLeadAsync(jobId, job.ForceClaude, job.Decision?.Complexity, failedLeads, active.Name, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// Puts <paramref name="active"/>, whose plan did not pass the validation, in <paramref name="rejected"/> when another
    /// lead that was not tried yet can take the next attempt; with none, the same lead tries again. The provider answered,
    /// so its health is not touched.
    /// </summary>
    internal async Task RejectAsync(
        string jobId, JobCreated job, ILead active, HashSet<string> failedLeads, HashSet<string> rejected, CancellationToken ct)
    {
        if (await NextLeadAsync(jobId, job.ForceClaude, job.Decision?.Complexity, Union(failedLeads, rejected), active.Name, ct)
            .ConfigureAwait(false) is not null)
            rejected.Add(active.Name);
    }

    private static HashSet<string> Union(HashSet<string> failedLeads, HashSet<string> rejected) =>
        new(failedLeads.Concat(rejected), StringComparer.OrdinalIgnoreCase);

    /// <summary>A Claude reserve lead takes over only while the Claude quota and call limits allow it.</summary>
    private Task<bool> ReserveLeadAllowedAsync(string jobId, bool force, CancellationToken ct) =>
        LeadAllowedAsync(fallbackLead?.Name, jobId, force, ct);

    private async Task<bool> LeadAllowedAsync(string? name, string jobId, bool force, CancellationToken ct) =>
        budget is null || !string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase)
        || (await budget.CheckClaudeCallAsync(jobId, force, ct).ConfigureAwait(false)).Action != BudgetAction.Refuse;

    /// <summary>
    /// The lead that takes over from <paramref name="current"/>: the reserve, the configured one or the escalation one,
    /// whichever first is not in <paramref name="failed"/>, has no open circuit, is within the budget and is not kept for complex
    /// tasks (<see cref="RouterOptions.ComplexOnly"/>); null when none is left.
    /// </summary>
    private async Task<ILead?> NextLeadAsync(
        string jobId, bool force, string? complexity, HashSet<string> failed, string current, CancellationToken ct)
    {
        var escalation = options.Value.Lead.EscalationProvider is { } name && !string.IsNullOrWhiteSpace(name)
            ? resolveLead?.Invoke(name.Trim()) : null;
        foreach (var candidate in new[] { fallbackLead, lead, escalation })
        {
            if (candidate is null or { IsAvailable: false }
                || failed.Contains(candidate.Name)
                || (!ReferenceEquals(candidate, lead) && ReservedWorkers.Blocks(candidate.Name, options.Value, complexity, force))
                || string.Equals(candidate.Name, current, StringComparison.OrdinalIgnoreCase)
                || health?.IsAvailable(candidate.Name) == false)
                continue;
            if (await LeadAllowedAsync(candidate.Name, jobId, force, ct).ConfigureAwait(false))
                return candidate;
        }
        return null;
    }

    /// <summary>Model/effort configured for the complexity the router estimated; null without one (current behavior) or for a non-Claude lead.</summary>
    internal static LeadTier? ComplexityTier(CapatazOptions root, string leadName, string? complexity) =>
        string.Equals(leadName, "claude", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(complexity)
            && root.Lead.ByComplexity.TryGetValue(complexity, out var tier) ? tier : null;

    /// <summary>Does the lead's error come from the provider (quota, rate limit, auth or billing, infrastructure)?</summary>
    private static bool IsProviderFailure(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && FailureClassifier.Classify(error).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited
            or FailureClass.ProviderAuthOrBilling or FailureClass.TransientInfra;
}

/// <param name="Lead">Null when <paramref name="Policy"/> does not let the call happen.</param>
/// <param name="Model">The model to plan with; null = the lead's own.</param>
internal sealed record LeadChoice(ILead? Lead, string? Model, PolicyChoice Policy);
