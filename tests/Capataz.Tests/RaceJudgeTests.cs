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
    public void Repro_passed_beats_a_smaller_diff()
    {
        var ranked = Ranked(
            Candidate(1, lines: 5),
            Candidate(2, lines: 50) with { ReproPassed = true });

        Assert.Equal(["race-2", "race-1"], ranked);
    }

    [Fact]
    public void Added_tests_beat_a_smaller_diff()
    {
        var ranked = Ranked(
            Candidate(1, lines: 5),
            Candidate(2, lines: 50) with { AddedTests = 2 });

        Assert.Equal(["race-2", "race-1"], ranked);
    }

    [Fact]
    public void Repro_comes_before_added_tests()
    {
        var ranked = Ranked(
            Candidate(1) with { AddedTests = 3 },
            Candidate(2) with { ReproPassed = true });

        Assert.Equal(["race-2", "race-1"], ranked);
    }

    [Fact]
    public void Smaller_diff_then_fewer_files_come_before_review_and_cost()
    {
        var ranked = Ranked(
            Candidate(1, Review(true), lines: 20, cost: 0.01m) with { ChangedFiles = 1 },
            Candidate(2, Review(false, "blocking"), lines: 10, cost: 0.9m) with { ChangedFiles = 3 },
            Candidate(3, Review(false, "blocking"), lines: 10, cost: 0.9m) with { ChangedFiles = 2 });

        Assert.Equal(["race-3", "race-2", "race-1"], ranked);
    }

    [Fact]
    public void Review_and_cost_only_break_ties_at_the_end()
    {
        var ranked = Ranked(
            Candidate(1, cost: 0.01m) with { ChangedFiles = 2 },
            Candidate(2, Review(true), cost: 0.50m) with { ChangedFiles = 2 },
            Candidate(3, Review(true), cost: 0.20m) with { ChangedFiles = 2 });

        Assert.Equal(["race-3", "race-2", "race-1"], ranked);
    }

    [Fact]
    public void TopTie_groups_candidates_within_tolerance_of_the_first()
    {
        var ranked = RaceJudge.Rank([Candidate(1, lines: 100), Candidate(2, lines: 119), Candidate(3, lines: 121)]);

        Assert.Equal(["race-1", "race-2"], RaceJudge.TopTie(ranked, 0.2).Select(c => c.SubtaskId));
    }

    [Fact]
    public void TopTie_excludes_candidates_outside_tolerance()
    {
        var ranked = RaceJudge.Rank([Candidate(1, lines: 100), Candidate(2, lines: 150)]);

        Assert.Equal(["race-1"], RaceJudge.TopTie(ranked, 0.2).Select(c => c.SubtaskId));
    }

    [Fact]
    public void TopTie_is_broken_by_a_different_repro_result()
    {
        var ranked = RaceJudge.Rank([Candidate(1, lines: 100) with { ReproPassed = true }, Candidate(2, lines: 100)]);

        Assert.Equal(["race-1"], RaceJudge.TopTie(ranked, 0.2).Select(c => c.SubtaskId));
    }

    [Fact]
    public void TopTie_is_broken_by_added_tests_and_touched_tests()
    {
        var added = RaceJudge.Rank([Candidate(1, lines: 100) with { AddedTests = 1 }, Candidate(2, lines: 100)]);
        var touched = RaceJudge.Rank([Candidate(1, lines: 100), Candidate(2, lines: 100) with { TouchedTests = true }]);

        Assert.Single(RaceJudge.TopTie(added, 0.2));
        Assert.Single(RaceJudge.TopTie(touched, 0.2));
    }

    [Fact]
    public void A_single_candidate_is_ranked_first()
    {
        Assert.Equal(["race-1"], Ranked(Candidate(1)));
    }
}
