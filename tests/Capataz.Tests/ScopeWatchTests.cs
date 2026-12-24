using Capataz.Core.Contracts;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class ScopeWatchTests
{
    private static readonly Plan Plan = new(
    [
        new Subtask("A", "A", "A", ["src/a.cs"], [], "done", "fake"),
        new Subtask("B", "B", "B", ["src/b.cs"], [], "done", "fake") { ContextFiles = ["src/a.cs"] },
        new Subtask("C", "C", "C", ["src/c.cs"], [], "done", "fake"),
    ]);

    [Theory]
    [InlineData("src\\a.cs", false, false)] // its own
    [InlineData("src/new.cs", true, false)] // of nobody
    [InlineData("src/b.cs", false, true)] // of one that runs
    [InlineData("src/c.cs", true, false)] // of one that does not run
    public void A_changed_file_is_classified_by_who_has_it(string file, bool unowned, bool overlap)
    {
        var report = ScopeWatch.Classify(Plan, "A", [file], id => id == "B");

        Assert.Equal((unowned, overlap), (report.Unowned.Count == 1, report.Overlaps.ContainsKey("B")));
    }

    [Fact]
    public void Who_runs_and_reads_a_changed_file_is_out_of_date() =>
        Assert.Equal(["B"], ScopeWatch.Stale(Plan, "A", ["src/a.cs"], id => id != "A").Keys);
}
