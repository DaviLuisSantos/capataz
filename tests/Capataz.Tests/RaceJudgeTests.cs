using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class RaceJudgeTests
{
    private static CriticReview Review(bool approved, params string[] severities) =>
        new(approved, "s", [.. severities.Select(s => new CriticFinding(s, "f", "m"))], "codex", 1);

    private static RaceCandidate Candidate(
        int order, CriticReview? review = null, int lines = 10, decimal cost = 0.1m) =>
        new($"race-{order}", $"w{order}", $"branch-{order}", review, lines, cost, order);

    private static string[] Ranked(params RaceCandidate[] candidates) =>
        [.. RaceJudge.Rank(candidates).Select(c => c.SubtaskId)];

    [Fact]
    public void Approved_comes_before_no_review_and_that_before_rejected()
    {
        var ranked = Ranked(
            Candidate(1, Review(false, "blocking")),
            Candidate(2),
            Candidate(3, Review(true)));

        Assert.Equal(["race-3", "race-2", "race-1"], ranked);
    }

    [Fact]
    public void Fewer_blocking_then_warning_then_note_findings_win()
    {
        var ranked = Ranked(
            Candidate(1, Review(false, "blocking", "blocking")),
            Candidate(2, Review(false, "blocking")),
            Candidate(3, Review(true, "warning", "warning")),
            Candidate(4, Review(true, "warning", "note", "note")),
            Candidate(5, Review(true, "warning", "note")));

        Assert.Equal(["race-5", "race-4", "race-3", "race-2", "race-1"], ranked);
    }

    [Fact]
    public void Ties_go_to_fewer_lines_then_lower_cost_then_plan_order()
    {
        var ranked = Ranked(
            Candidate(1, lines: 30, cost: 0.01m),
            Candidate(2, lines: 10, cost: 0.50m),
            Candidate(3, lines: 10, cost: 0.20m),
            Candidate(4, lines: 10, cost: 0.20m));

        Assert.Equal(["race-3", "race-4", "race-2", "race-1"], ranked);
    }

    [Fact]
    public void A_candidate_that_touched_tests_ranks_after_one_that_did_not_even_with_a_better_review()
    {
        var ranked = Ranked(
            Candidate(1, Review(true)) with { TouchedTests = true },
            Candidate(2, Review(false, "blocking")),
            Candidate(3) with { TouchedTests = true });

        Assert.Equal(["race-2", "race-1", "race-3"], ranked);
    }

    [Fact]
    public void A_single_candidate_is_ranked_first()
    {
        Assert.Equal(["race-1"], Ranked(Candidate(1)));
    }
}
