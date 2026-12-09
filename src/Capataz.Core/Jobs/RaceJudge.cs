using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>A contestant that passed its checks. <paramref name="Order"/> is its position in the plan.</summary>
public sealed record RaceCandidate(
    string SubtaskId, string Worker, string Branch, CriticReview? Review, int ChangedLines, decimal CostUsd, int Order, bool TouchedTests = false);

public static class RaceJudge
{
    /// <summary>
    /// Best first: one that did not modify or delete existing tests, then an approved review, then none, then a rejected one; fewer blocking, warning and note findings; fewer changed
    /// lines; lower cost; the plan's order.
    /// </summary>
    public static IReadOnlyList<RaceCandidate> Rank(IEnumerable<RaceCandidate> candidates) =>
        candidates
            .OrderBy(c => c.TouchedTests ? 1 : 0)
            .ThenBy(c => Tier(c.Review))
            .ThenBy(c => Count(c.Review, "blocking"))
            .ThenBy(c => Count(c.Review, "warning"))
            .ThenBy(c => Count(c.Review, "note"))
            .ThenBy(c => c.ChangedLines)
            .ThenBy(c => c.CostUsd)
            .ThenBy(c => c.Order)
            .ToList();

    private static int Tier(CriticReview? review) => review is null ? 1 : review.Approved ? 0 : 2;

    private static int Count(CriticReview? review, string severity) =>
        review?.Findings.Count(f => string.Equals(f.Severity, severity, StringComparison.OrdinalIgnoreCase)) ?? 0;
}
