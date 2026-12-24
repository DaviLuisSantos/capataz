using Capataz.Core.Contracts;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

/// <summary>Where the subtasks of a job stand while it runs.</summary>
public class SwarmBoardOrderTests
{
    private static SwarmBoard Board(params (string Id, string[] DependsOn)[] subtasks) => new(
        new Plan([.. subtasks.Select(s => new Subtask(s.Id, s.Id, s.Id, [], s.DependsOn, "done", "fake"))]),
        [.. subtasks.Select(s => s.Id)]);

    [Fact]
    public void A_failure_takes_down_direct_and_transitive_dependents_even_when_the_plan_lists_them_before_their_dependency()
    {
        // C is listed before B and A, and B before A: the dependents come before their dependencies.
        var board = Board(("C", ["B"]), ("B", ["A"]), ("A", []), ("D", []));
        var blocked = board.Fail("A");
        Assert.Equal(["C", "B"], blocked);
        foreach (var id in blocked)
            board.Skip(id);

        Assert.Equal(["D"], board.Ready());
        Assert.Equal(["C", "B", "A", "D"], board.Missing);
    }
}
