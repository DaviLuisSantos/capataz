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
            : request.Candidates.Select(catalog.Get).ToList();
        return Decide(candidates, "read-only by default");
    }

    /// <param name="candidates">Already eligible; ties in cost rank keep their order.</param>
    public static RouteDecision Decide(IReadOnlyList<WorkerEntry> candidates, string reason) =>
        new(Question: true, Worker: PickWorker(candidates), Model: null, Effort: null, Plan: false, reason, Source);

    private static string PickWorker(IReadOnlyList<WorkerEntry> candidates) =>
        candidates.Where(c => !c.Direct).MinBy(c => c.CostRank)?.Name
        ?? candidates.FirstOrDefault()?.Name
        ?? "dsh";
}
