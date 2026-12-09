using Capataz.Core.Events;

namespace Capataz.Core.Jobs;

/// <summary>A contestant that passed its checks. <paramref name="Order"/> is its position in the plan.</summary>
public sealed record RaceCandidate(
    string SubtaskId, string Worker, string Branch, CriticReview? Review, int ChangedLines, decimal CostUsd, int Order, bool TouchedTests = false,
    bool ReproPassed = false, int AddedTests = 0, int ChangedFiles = 0);

public static class RaceJudge
{
    /// <summary>
    /// Best first: one that did not modify or delete existing tests; repro passed; added tests; fewer changed lines; fewer changed files; then an approved review, then none,
    /// then a rejected one, with fewer blocking, warning and note findings; lower cost; the plan's order.
    /// </summary>
    public static IReadOnlyList<RaceCandidate> Rank(IEnumerable<RaceCandidate> candidates) =>
        candidates
            .OrderBy(c => c.TouchedTests ? 1 : 0)
            .ThenBy(c => c.ReproPassed ? 0 : 1)
            .ThenBy(c => c.AddedTests > 0 ? 0 : 1)
            .ThenBy(c => c.ChangedLines)
            .ThenBy(c => c.ChangedFiles)
            .ThenBy(c => Tier(c.Review))
            .ThenBy(c => Count(c.Review, "blocking"))
            .ThenBy(c => Count(c.Review, "warning"))
            .ThenBy(c => Count(c.Review, "note"))
            .ThenBy(c => c.CostUsd)
            .ThenBy(c => c.Order)
            .ToList();

    /// <summary>
    /// The tied group at the top of <paramref name="ranked"/>: same TouchedTests, ReproPassed and AddedTests>0 as the first, and changed lines within
    /// <paramref name="tolerance"/> (relative) of the first. Keeps the ranked order.
    /// </summary>
    public static IReadOnlyList<RaceCandidate> TopTie(IReadOnlyList<RaceCandidate> ranked, double tolerance)
    {
        if (ranked.Count == 0) return [];
        var first = ranked[0];
        var limit = first.ChangedLines * (1 + Math.Max(0, tolerance));
        return [.. ranked.Where(c =>
            c.TouchedTests == first.TouchedTests
            && c.ReproPassed == first.ReproPassed
            && (c.AddedTests > 0) == (first.AddedTests > 0)
            && c.ChangedLines <= limit)];
    }

    private static int Tier(CriticReview? review) => review is null ? 1 : review.Approved ? 0 : 2;

    private static int Count(CriticReview? review, string severity) =>
        review?.Findings.Count(f => string.Equals(f.Severity, severity, StringComparison.OrdinalIgnoreCase)) ?? 0;
}
