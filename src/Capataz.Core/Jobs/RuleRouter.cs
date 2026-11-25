namespace Capataz.Core.Jobs;

/// <summary>
/// Local routing used when the model cannot decide: the safe and cheap choice, a question without a plan, answered
/// by `dsh` (or, when it is not a candidate, by the first candidate that is not `claude`).
/// </summary>
public sealed class RuleRouter : IRouter
{
    public const string Source = "rules";

    public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Decide(request.Candidates, "read-only by default"));
    }

    public static RouteDecision Decide(IReadOnlyList<string> candidates, string reason) =>
        new(Question: true, Worker: PickWorker(candidates), Model: null, Effort: null, Plan: false, reason, Source);

    private static string PickWorker(IReadOnlyList<string> candidates) =>
        candidates.FirstOrDefault(c => Is(c, "dsh"))
        ?? candidates.FirstOrDefault(c => !Is(c, "claude"))
        ?? candidates.FirstOrDefault()
        ?? "dsh";

    private static bool Is(string worker, string name) => string.Equals(worker, name, StringComparison.OrdinalIgnoreCase);
}
