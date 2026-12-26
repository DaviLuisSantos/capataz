using Capataz.Core.Contracts;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

/// <summary>Where the subtasks of a job stand while it runs.</summary>
public class SwarmBoardTests
{
    [Fact]
    public void Revoked_attempt_cannot_complete_or_fail_its_replacement()
    {
        var board = Board(("A", []));
        var first = board.Claim("A", "member")!;
        Assert.True(board.Start("A", first));
        Assert.True(board.Revoke("A"));
        var replacement = board.Claim("A", "member")!;
        Assert.NotEqual(first, replacement);
        Assert.Equal(2, board.Attempt("A"));
        Assert.False(board.Succeed("A", first));
        Assert.False(board.Fail("A", first));
        Assert.True(board.Succeed("A", replacement));
        Assert.Equal(["A"], board.Completed);
    }

    [Fact]
    public void Member_may_hold_only_one_claimed_or_running_task()
    {
        var board = Board(("A", []), ("B", []));
        var first = board.Claim("A", "member")!;
        Assert.Null(board.Claim("B", "member"));
        Assert.True(board.Start("A", first));
        Assert.Null(board.Claim("B", "member"));
        Assert.True(board.Succeed("A", first));
        Assert.NotNull(board.Claim("B", "member"));
    }

    private static SwarmBoard Board(params (string Id, string[] DependsOn)[] subtasks) => new(
        new Plan([.. subtasks.Select(s => new Subtask(s.Id, s.Id, s.Id, [], s.DependsOn, "done", "fake"))]),
        [.. subtasks.Select(s => s.Id)]);

    [Fact]
    public void A_subtask_is_ready_only_after_its_dependencies_and_a_forgotten_one_stays_unfinished()
    {
        var board = Board(("A", []), ("B", ["A"]), ("C", []));
        Assert.Equal(["A", "C"], board.Ready());

        board.Start("A");
        Assert.Equal(["C"], board.Ready());
        board.Succeed("A");
        Assert.Equal(["B", "C"], board.Ready());

        board.Start("B");
        board.Succeed("B");
        // Nobody started C: the job must not count as done.
        Assert.Equal(["C"], board.Unfinished);
        Assert.Equal(["A", "B"], board.Completed);
    }

    [Fact]
    public void A_failure_takes_down_only_what_depends_on_it()
    {
        // C is listed before the subtask it depends on: the order of the plan must not matter.
        var board = Board(("C", ["B"]), ("A", []), ("B", ["A"]), ("D", []));
        board.Start("A");

        var blocked = board.Fail("A");
        Assert.Equal(["C", "B"], blocked);
        foreach (var id in blocked)
            board.Skip(id);

        Assert.Equal(["D"], board.Ready());
        Assert.Equal(["C", "A", "B", "D"], board.Missing);
    }
}
