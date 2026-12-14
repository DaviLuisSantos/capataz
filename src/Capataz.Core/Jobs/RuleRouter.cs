using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// Local routing used when the model cannot decide: the safe and cheap choice, a question without a plan, answered
/// by the eligible worker of lowest cost rank that is not direct (`dsh` before `codex`; `claude` only when alone).
/// </summary>
public sealed class RuleRouter(IWorkerCatalog catalog) : IRouter
{
    public const string Source = "rules";

    public async Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var eligibility = await catalog.EligibleAsync(request.Candidates, request.ForceClaude, ct).ConfigureAwait(false);
        var candidates = eligibility.Eligible.Count > 0
            ? eligibility.Eligible
            : (request.AutoWorkers ? eligibility.Fallback(request.Candidates) : request.Candidates).Select(catalog.Get).ToList();
        return Decide(candidates, "read-only by default", request.Prompt);
    }

    /// <param name="candidates">Already eligible; ties in cost rank keep their order.</param>
    /// <param name="prompt">When given, the exit (answer, plan or direct) comes from <see cref="RuleAdvisor"/>;
    /// without it the decision is a question, the safe choice.</param>
    public static RouteDecision Decide(IReadOnlyList<WorkerEntry> candidates, string reason, string? prompt = null,
        RouteSignals? signals = null, RouterOptions? router = null, bool leadIsFree = false)
    {
        var worker = PickWorker(candidates, prompt, signals, router, leadIsFree);
        var exit = "answer";
        if (prompt is not null)
        {
            var advice = RuleAdvisor.Suggest(new AdvisorInput(prompt, null, candidates, signals ?? RouteSignals.Empty, Router: router, LeadIsFree: leadIsFree));
            exit = advice.Exit;
        }

        var direct = candidates.FirstOrDefault(c => string.Equals(c.Name, worker, StringComparison.OrdinalIgnoreCase))?.Direct == true;
        // A direct worker has no shell and edits nothing: it only answers.
        var question = exit == "answer" || direct;
        var plan = exit == "plan" && !direct;
        return new RouteDecision(question, worker, Model: null, Effort: null, plan, reason, Source,
            Exit: question ? "answer" : plan ? "plan" : "direct");
    }

    private static string PickWorker(IReadOnlyList<WorkerEntry> candidates, string? prompt, RouteSignals? signals,
        RouterOptions? router, bool leadIsFree = false)
    {
        bool? simple = prompt is null ? null : PlanHeuristic.IsSimple(prompt);
        return ProviderRanking.Rank(candidates, new RankContext(Quotas: signals?.Quotas,
            Simple: simple, Order: router?.OrderFor(simple), LeadIsFree: leadIsFree)).FirstOrDefault()?.Name
            ?? "dsh";
    }
}
