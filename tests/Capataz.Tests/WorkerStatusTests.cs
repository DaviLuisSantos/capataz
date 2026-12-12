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

    [Theory]
    [InlineData("STATUS: no_changes - already fixed")]
    [InlineData("status: No_Changes — already fixed")]
    [InlineData("**STATUS:** no_changes - already fixed")]
    [InlineData("**STATUS: no_changes - already fixed**")]
    [InlineData("`STATUS: no_changes - already fixed`")]
    [InlineData("```\nSTATUS: no_changes - already fixed\n```")]
    public void A_no_changes_line_after_text_gives_the_reason(string line)
    {
        var report = WorkerStatus.Parse("Checked.\n\n" + line);

        Assert.Equal(new WorkerReport("Checked.", null, "already fixed"), report);
    }

    [Theory]
    [InlineData("STATUS: no_changes - already fixed")]
    [InlineData("\n**STATUS: no_changes - already fixed**\n")]
    public void A_message_that_is_only_the_no_changes_line_is_the_reason(string message)
    {
        Assert.Equal(new WorkerReport("already fixed", null, "already fixed"), WorkerStatus.Parse(message));
    }

    [Fact]
    public void A_no_changes_line_without_a_reason_declares_nothing()
    {
        Assert.Equal(new WorkerReport("STATUS: no_changes", null), WorkerStatus.Parse("STATUS: no_changes"));
    }

    [Fact]
    public void A_fence_that_closes_an_earlier_block_stays()
    {
        var report = WorkerStatus.Parse("```\ncode\nSTATUS: complete\n```");

        Assert.Equal("```\ncode\n```", report.Message);
    }

    [Fact]
    public void A_block_before_the_line_is_kept_whole()
    {
        var report = WorkerStatus.Parse("```\ncode\n```\nSTATUS: complete");

        Assert.Equal("```\ncode\n```", report.Message);
    }
}
