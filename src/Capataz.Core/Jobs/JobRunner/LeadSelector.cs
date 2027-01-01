using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Privacy;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Picks the lead of each planning attempt, moving to another one when a lead fails on its provider. With none left, says
/// which one out of quota comes back first, so the job waits for it.
/// </summary>
/// <param name="leadNames">Every registered lead, in the order they are tried after the configured ones.</param>
internal sealed class LeadSelector(
    ILead lead, ILead? fallbackLead, Func<string, ILead?>? resolveLead, IReadOnlyList<string>? leadNames, IModelPolicy policy,
    IBudgetGuard? budget, IWorkerHealth? health, IOptions<CapatazOptions> options)
{
    /// <summary>The configured lead, whose plans are the ones that may be reused.</summary>
    internal ILead Configured => lead;

    /// <summary>
    /// The lead and the model of an attempt, as the policy routes it; no lead when the policy stops the job or when every
    /// lead is out and one of them only lacks quota (<see cref="LeadChoice.Out"/>).
    /// </summary>
    /// <param name="failedLeads">The leads that already failed on their provider in this job.</param>
    /// <param name="rejected">The leads whose plan was invalid, see <see cref="RejectAsync"/>.</param>
    internal async Task<LeadChoice> ChooseAsync(
        string jobId, JobCreated job, int attempt, Dictionary<string, LeadFailure> failedLeads, HashSet<string> rejected,
        CancellationToken ct)
    {
        var choice = await PickAsync(jobId, job, attempt, failedLeads, rejected, ct).ConfigureAwait(false);
        if (FreeLeadsOnly && (choice.Out is not null || (choice.Lead is { } picked && !IsFree(picked))))
            PauseForFreeCalls(ct);
        return choice;
    }

    /// <summary>A free lead ran out of the calls of this job: the plan does not become paid for that.</summary>
    private static bool FreeLeadsOnly => FreeCallScope.Current?.LeadLimit is not null;

    private bool IsFree(ILead candidate) => candidate.Name.ToLowerInvariant() switch
    {
        "gemini" => options.Value.Gemini.FreeTierOnly,
        "openrouter" => options.Value.OpenRouter.Models.All(OpenRouterLimits.IsFreeModel),
        _ => false,
    };

    private static void PauseForFreeCalls(CancellationToken ct)
    {
        var calls = FreeCallScope.Current!;
        calls.Stop(calls.LeadLimit!);
        ct.ThrowIfCancellationRequested();
        calls.Token.ThrowIfCancellationRequested();
    }

    private async Task<LeadChoice> PickAsync(
        string jobId, JobCreated job, int attempt, Dictionary<string, LeadFailure> failedLeads, HashSet<string> rejected,
        CancellationToken ct)
    {
        var tier = ComplexityTier(options.Value, lead.Name, job.Decision?.Complexity);
        var choice = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, jobId, null, attempt, 0, lead.Name, tier?.Model, tier?.Effort,
                fallbackLead is null ? [] : [fallbackLead.Name], job.ForceClaude, RouteReasons.Plan,
                EscalatedFromDirect: !string.IsNullOrWhiteSpace(job.PriorFailure), Complexity: job.Decision?.Complexity),
            ct).ConfigureAwait(false);
        // A lead already out of quota does not stop the job for its budget: another one takes the plan, or the job waits.
        if (!choice.Proceed && !IsOutOfQuota(lead.Name, failedLeads) && DataScope.Refusal(lead.Name) is null)
            return new LeadChoice(null, null, choice);

        var active = choice.Route.Reason == RouteReasons.LeadFallback ? fallbackLead!
            : string.Equals(choice.Route.Worker, lead.Name, StringComparison.OrdinalIgnoreCase) ? lead
            : string.Equals(choice.Route.Worker, fallbackLead?.Name, StringComparison.OrdinalIgnoreCase) ? fallbackLead!
            : resolveLead?.Invoke(choice.Route.Worker) ?? lead;
        if (!active.CanStart && fallbackLead is not null
            && !ReservedWorkers.Blocks(fallbackLead.Name, options.Value, job.Decision?.Complexity, job.ForceClaude)
            && await ReserveLeadAllowedAsync(jobId, job.ForceClaude, ct).ConfigureAwait(false))
            active = fallbackLead;
        // The model belongs to the routed lead: another one that takes its place uses its own.
        var model = string.Equals(active.Name, choice.Route.Worker, StringComparison.OrdinalIgnoreCase) ? choice.Route.Model : null;

        // A lead that failed on the provider (quota, rate limit, auth, infrastructure), wrote an invalid plan or whose circuit
        // is open does not get the next attempt: the reserve lead takes it, with a model of its own.
        var refusal = DataScope.Refusal(active.Name, model);
        var providerOut = refusal is not null || (FreeLeadsOnly && !IsFree(active)) || failedLeads.ContainsKey(active.Name) || health?.IsAvailable(active.Name) == false;
        if (!providerOut && !rejected.Contains(active.Name))
            return new LeadChoice(active, model, choice);

        var next = await NextLeadAsync(jobId, job, [.. failedLeads.Keys, .. rejected], active.Name, providerOut, ct).ConfigureAwait(false);
        if (next is null && providerOut)
        {
            // Better a lead whose plan was invalid than waiting for the quota of another one.
            next = await NextLeadAsync(jobId, job, [.. failedLeads.Keys], active.Name, true, ct).ConfigureAwait(false);
            if (next is null && FirstBack(job, failedLeads) is { } back
                && (back.ComesBack || IsOutOfQuota(active.Name, failedLeads)))
                return new LeadChoice(null, null, choice, back);
            // No lead the privacy level allows is left: the plan is not asked to one it refuses.
            if (next is null && refusal is not null)
                return new LeadChoice(null, null, choice with { Proceed = false, StopReason = refusal });
        }
        return next is null ? new LeadChoice(active, model, choice) : new LeadChoice(next, null, choice);
    }

    /// <summary>
    /// Asked again during a wait: null once a lead can be asked for the plan, else the lead that comes back first. The
    /// leads whose quota came back, or that failed on the infrastructure, leave <paramref name="failedLeads"/>.
    /// </summary>
    internal async Task<LeadsOut?> StillOutAsync(JobCreated job, Dictionary<string, LeadFailure> failedLeads, CancellationToken ct)
    {
        foreach (var (name, failure) in failedLeads.ToList())
        {
            if (health?.IsAvailable(name) == true
                && (FailureClassifier.ComesBack(failure.Error) ? failure.Blocked : FailureClassifier.Classify(failure.Error).Class == FailureClass.TransientInfra))
                failedLeads.Remove(name);
        }
        // Without the job id the budget check records nothing: this runs at every look at the quotas.
        return await NextLeadAsync(null, job, [.. failedLeads.Keys], null, true, ct).ConfigureAwait(false) is null
            ? FirstBack(job, failedLeads) : null;
    }

    /// <summary>
    /// Records in the health of <paramref name="active"/> and in <paramref name="failedLeads"/> how its attempt went. True
    /// when the attempt does not count: a provider that is down says nothing about the request, so it does not use up one of
    /// the planning attempts while another lead is left or the quota of one comes back.
    /// </summary>
    internal async Task<bool> RecordAsync(
        string jobId, JobCreated job, ILead active, LeadResult result, Dictionary<string, LeadFailure> failedLeads, CancellationToken ct)
    {
        if (result.Plan is not null)
        {
            health?.RecordSuccess(active.Name);
            failedLeads.Remove(active.Name);
            return false;
        }
        if (!result.ModelOnly && !IsProviderFailure(result.Error))
            return false;

        var error = result.Error ?? "";
        if (!result.ModelOnly)
            health?.RecordFailure(active.Name, error);
        failedLeads[active.Name] = new LeadFailure(
            error, health?.IsAvailable(active.Name) == false, health?.GetStatus(active.Name).CircuitOpenUntil);
        if (FreeLeadsOnly)
        {
            if (await NextLeadAsync(jobId, job, [.. failedLeads.Keys], active.Name, true, ct).ConfigureAwait(false) is null)
                PauseForFreeCalls(ct);
            return true;
        }
        return FailureClassifier.ComesBack(error) || FirstBack(job, failedLeads) is { ComesBack: true }
            || await NextLeadAsync(jobId, job, [.. failedLeads.Keys], active.Name, true, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// Puts <paramref name="active"/>, whose plan did not pass the validation, in <paramref name="rejected"/> when another
    /// lead that was not tried yet can take the next attempt; with none, the same lead tries again. The provider answered,
    /// so its health is not touched.
    /// </summary>
    internal async Task RejectAsync(
        string jobId, JobCreated job, ILead active, Dictionary<string, LeadFailure> failedLeads, HashSet<string> rejected,
        CancellationToken ct)
    {
        if (await NextLeadAsync(jobId, job, [.. failedLeads.Keys, .. rejected], active.Name, false, ct).ConfigureAwait(false) is not null)
            rejected.Add(active.Name);
    }

    /// <summary>A Claude reserve lead takes over only while the Claude quota and call limits allow it.</summary>
    private Task<bool> ReserveLeadAllowedAsync(string jobId, bool force, CancellationToken ct) =>
        LeadAllowedAsync(fallbackLead?.Name, jobId, force, ct);

    private async Task<bool> LeadAllowedAsync(string? name, string? jobId, bool force, CancellationToken ct) =>
        budget is null || !string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase)
        || (await budget.CheckClaudeCallAsync(jobId, force, ct).ConfigureAwait(false)).Action != BudgetAction.Refuse;

    /// <summary>
    /// The lead that takes over from <paramref name="current"/>: the first of <see cref="Leads"/> that is not in
    /// <paramref name="excluded"/>, has no open circuit and is within the budget; null when none is left.
    /// </summary>
    private async Task<ILead?> NextLeadAsync(
        string? jobId, JobCreated job, IReadOnlyList<string> excluded, string? current, bool every, CancellationToken ct)
    {
        foreach (var candidate in Leads(job, every))
        {
            if (excluded.Contains(candidate.Name, StringComparer.OrdinalIgnoreCase)
                || string.Equals(candidate.Name, current, StringComparison.OrdinalIgnoreCase)
                || health?.IsAvailable(candidate.Name) == false)
                continue;
            if (await LeadAllowedAsync(candidate.Name, jobId, job.ForceClaude, ct).ConfigureAwait(false))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// The leads that can plan this job, in the order they are tried: the reserve, the configured one, the escalation one and,
    /// with <paramref name="every"/>, the other registered ones. Without those kept for complex tasks
    /// (<see cref="RouterOptions.ComplexOnly"/>).
    /// </summary>
    private IEnumerable<ILead> Leads(JobCreated job, bool every)
    {
        var escalation = options.Value.Lead.EscalationProvider is { } name && !string.IsNullOrWhiteSpace(name)
            ? resolveLead?.Invoke(name.Trim()) : null;
        var others = every ? (leadNames ?? []).Select(n => resolveLead?.Invoke(n)) : [];
        return new[] { fallbackLead, lead, escalation }.Concat(others).OfType<ILead>()
            .Where(c => c.IsAvailable && DataScope.Refusal(c.Name) is null && (!FreeLeadsOnly || IsFree(c))
                && (ReferenceEquals(c, lead)
                    || !ReservedWorkers.Blocks(c.Name, options.Value, job.Decision?.Complexity, job.ForceClaude)));
    }

    /// <summary>Of the leads out of quota, the one that comes back first; null when none is out for that.</summary>
    private LeadsOut? FirstBack(JobCreated job, Dictionary<string, LeadFailure> failedLeads) =>
        Leads(job, every: true).Select(l => l.Name).Concat(failedLeads.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => IsOutOfQuota(name, failedLeads))
            .Select(name =>
            {
                var failure = failedLeads.GetValueOrDefault(name);
                return new LeadsOut(name, OutReason(name, failedLeads)!, health?.GetStatus(name).CircuitOpenUntil ?? failure?.Until,
                    failure?.Blocked == true || health?.IsAvailable(name) == false);
            })
            .OrderByDescending(o => o.ComesBack).ThenBy(o => o.Until ?? DateTimeOffset.MaxValue)
            .FirstOrDefault();

    private bool IsOutOfQuota(string name, Dictionary<string, LeadFailure> failedLeads) =>
        FailureClassifier.ComesBack(OutReason(name, failedLeads));

    /// <summary>The provider error that keeps a lead out: the one of this job, else the one that opened its circuit.</summary>
    private string? OutReason(string name, Dictionary<string, LeadFailure> failedLeads) =>
        failedLeads.TryGetValue(name, out var failure) ? failure.Error
        : health?.IsAvailable(name) == false ? health.GetStatus(name).LastFailureReason
        : null;

    /// <summary>
    /// Model/effort of the first attempt for the complexity the router estimated. Claude: the configured one, null without a
    /// complexity. Anthropic API: the one of <see cref="ModelTiers"/>, also without a complexity. Null for any other lead:
    /// <see cref="ModelPolicy"/> picks the tier of gemini, codex and dsh from the complexity of the request.
    /// </summary>
    internal static LeadTier? ComplexityTier(CapatazOptions root, string leadName, string? complexity)
    {
        if (string.Equals(leadName, AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase))
        {
            var pick = ModelTiers.Pick(AnthropicOptions.ProviderName, ModelTaskKind.Plan, complexity, 1, root);
            return new LeadTier { Model = pick.Model, Effort = pick.Effort };
        }
        return string.Equals(leadName, "claude", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(complexity)
            && root.Lead.ByComplexity.TryGetValue(complexity, out var tier) ? tier : null;
    }

    /// <summary>Does the lead's error come from the provider (quota, rate limit, auth or billing, infrastructure)?</summary>
    private static bool IsProviderFailure(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && FailureClassifier.Classify(error).Class is FailureClass.QuotaExhausted or FailureClass.RateLimited
            or FailureClass.ProviderAuthOrBilling or FailureClass.TransientInfra;
}

/// <param name="Lead">Null when <paramref name="Policy"/> does not let the call happen, or with <paramref name="Out"/>.</param>
/// <param name="Model">The model to plan with; null = the lead's own.</param>
/// <param name="Out">Set when no lead can be asked and one of them only lacks quota.</param>
internal sealed record LeadChoice(ILead? Lead, string? Model, PolicyChoice Policy, LeadsOut? Out = null);

/// <summary>No lead can be asked: <paramref name="Lead"/> is the one whose quota comes back first.</summary>
/// <param name="Reason">The error of its provider.</param>
/// <param name="Until">When its circuit closes; null when unknown.</param>
/// <param name="ComesBack">False when no circuit was opened for it, so nothing tells when to ask again.</param>
internal sealed record LeadsOut(string Lead, string Reason, DateTimeOffset? Until, bool ComesBack);

/// <summary>How a lead failed on its provider in this job.</summary>
/// <param name="Blocked">The failure left its circuit open, until <paramref name="Until"/>.</param>
internal sealed record LeadFailure(string Error, bool Blocked, DateTimeOffset? Until);
