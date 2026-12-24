using Capataz.Core.Contracts;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class WorkerStatusTests
{
    [Theory]
    [InlineData("STATUS: complete")]
    [InlineData("status: Complete.")]
    [InlineData("**STATUS:** complete")]
    [InlineData("**STATUS: complete**")]
    [InlineData("`STATUS: complete`")]
    [InlineData("> __Status__: COMPLETE")]
    [InlineData("- STATUS: complete")]
    [InlineData("STATUS: complete\n\n")]
    [InlineData("STATUS: complete\r\n")]
    [InlineData("```\nSTATUS: complete\n```")]
    [InlineData("STATUS: complete\n---")]
    public void A_complete_line_is_removed(string line)
    {
        var report = WorkerStatus.Parse("Done.\n\n" + line);

        Assert.Equal(new WorkerReport("Done.", null), report);
    }

    [Theory]
    [InlineData("STATUS: partial - items #64 and #65", "items #64 and #65")]
    [InlineData("status: Partial — items #64", "items #64")]
    [InlineData("STATUS: partial: items #64", "items #64")]
    [InlineData("**STATUS:** partial - items #64", "items #64")]
    [InlineData("**STATUS: partial** - items #64", "items #64")]
    [InlineData("**STATUS: partial - items #64**", "items #64")]
    [InlineData("`STATUS: partial - items #64`", "items #64")]
    [InlineData("### STATUS: **partial** – items #64", "items #64")]
    [InlineData("STATUS: partial - rename `Foo`", "rename `Foo`")]
    [InlineData("STATUS: partial - `Foo` is missing", "`Foo` is missing")]
    [InlineData("STATUS: partial - .NET build", ".NET build")]
    [InlineData("STATUS: partial", "the worker did not say what is left")]
    public void A_partial_line_says_what_is_left(string line, string left)
    {
        var report = WorkerStatus.Parse("Did some.\r\n\r\n" + line);

        Assert.Equal(new WorkerReport("Did some.", left), report);
    }

    [Theory]
    [InlineData("Done.")]
    [InlineData("")]
    [InlineData("Status: completely rewritten")]
    [InlineData("Status: complete rewrite of the parser")]
    [InlineData("Status: partially done")]
    [InlineData("STATUS: partial - x\n\nThat line is only an example.")]
    [InlineData("<instruction: end your final message with one line: STATUS: complete, or STATUS: partial - <what is left>>")]
    public void A_message_without_the_line_is_complete_and_unchanged(string message)
    {
        Assert.Equal(new WorkerReport(message, null), WorkerStatus.Parse(message));
    }

    [Fact]
    public void No_message_stays_no_message() => Assert.Equal(new WorkerReport(null, null), WorkerStatus.Parse(null));

    [Theory]
    [InlineData("STATUS: complete", null)]
    [InlineData("\n**STATUS: partial - all of it**\n", "all of it")]
    public void A_message_that_is_only_the_line_has_no_text(string message, string? left)
    {
        Assert.Equal(new WorkerReport(null, left), WorkerStatus.Parse(message));
    }

    [Fact]
    public void A_fence_that_closes_an_earlier_block_stays()
    {
        var report = WorkerStatus.Parse("```\ncode\nSTATUS: complete\n```");

        Assert.Equal("```\ncode\n```", report.Message);
    }

    [Theory]
    [InlineData("MEMORY: m12=useful, m15=wrong\nSTATUS: complete")]
    [InlineData("**Memory:** `M12`=Useful, `m15`=WRONG, m9=maybe, x1=useful\n\n**STATUS: complete**")]
    [InlineData("```\nMEMORY: m12=useful, m15=wrong\nSTATUS: complete\n```")]
    public void The_memory_line_before_the_status_is_read_and_removed(string lines)
    {
        var report = WorkerStatus.Parse("Done.\n\n" + lines);

        Assert.Equal("Done.", report.Message);
        Assert.Equal([new MemoryVote("m12", true), new MemoryVote("m15", false)], report.MemoryVotes);
    }

    [Fact]
    public void Prose_about_memory_before_the_status_stays()
    {
        var report = WorkerStatus.Parse("Memory: usage went down.\nSTATUS: complete");

        Assert.Equal(new WorkerReport("Memory: usage went down.", null), report);
    }

    [Fact]
    public void The_lines_for_the_other_workers_are_read_and_removed()
    {
        var report = WorkerStatus.Parse(
            "Done. Found: nothing odd.\n\n- **NEEDS:** `./src/Api.cs` - the route is there\nNEEDS: the file of the routes\n"
            + "TASK: update the docs\nCHANGED: Api.Save(int) - takes an id\nMEMORY: m1=useful\nFOUND: src/Db.cs:12 - has a lock\nSTATUS: partial - the route");

        // The second NEEDS has no path: it and what is above it are text.
        Assert.Equal("Done. Found: nothing odd.\n\n- **NEEDS:** `./src/Api.cs` - the route is there\nNEEDS: the file of the routes", report.Message);
        Assert.Equal("the route", report.Partial);

        var handoff = WorkerStatus.Parse("Done.\n- **NEEDS:** `./src/Api.cs` - the route is there\nTASK: update the docs\nSTATUS: complete").Handoff!;
        Assert.Equal(new HandoffNote("src/Api.cs", "the route is there"), Assert.Single(handoff.Needs));
        Assert.Equal("update the docs", Assert.Single(handoff.Tasks));
    }

    [Fact]
    public void A_block_before_the_line_is_kept_whole()
    {
        var report = WorkerStatus.Parse("```\ncode\n```\nSTATUS: complete");

        Assert.Equal("```\ncode\n```", report.Message);
    }
}
