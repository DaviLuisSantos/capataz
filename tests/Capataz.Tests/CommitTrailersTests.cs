using Capataz.Core.Git;

namespace Capataz.Tests;

public class CommitTrailersTests
{
    [Fact]
    public void Append_puts_the_trailers_after_a_blank_line_and_Parse_reads_them_back()
    {
        var message = CommitTrailers.Append("Fix the parser\n\nLonger body.", "task-1", "sub-2");

        Assert.Equal("Fix the parser\n\nLonger body.\n\nCapataz-Task: task-1\nCapataz-Subtask: sub-2\n", message);
        Assert.Equal(("task-1", "sub-2"), CommitTrailers.Parse(message));
    }

    [Fact]
    public void Append_without_a_subtask_writes_only_the_task_trailer()
    {
        var message = CommitTrailers.Append("Single line", "task-1", null);

        Assert.Equal("Single line\n\nCapataz-Task: task-1\n", message);
        Assert.Equal(("task-1", (string?)null), CommitTrailers.Parse(message));
    }

    [Fact]
    public void Append_joins_an_existing_trailer_block()
    {
        var message = CommitTrailers.Append("Subject\n\nBody\n\nSigned-off-by: Someone <a@b.c>", "t", null);

        Assert.Equal("Subject\n\nBody\n\nSigned-off-by: Someone <a@b.c>\nCapataz-Task: t\n", message);
        Assert.Equal(("t", (string?)null), CommitTrailers.Parse(message));
    }

    [Fact]
    public void Parse_returns_nulls_when_there_are_no_trailers()
    {
        Assert.Equal(((string?)null, (string?)null), CommitTrailers.Parse("Just a message\n\nwith a body"));
        Assert.Equal(((string?)null, (string?)null), CommitTrailers.Parse(""));
    }

    [Fact]
    public void Parse_ignores_a_trailer_that_is_not_in_the_last_paragraph()
    {
        Assert.Equal(((string?)null, (string?)null), CommitTrailers.Parse("Capataz-Task: old\n\nand then more text"));
    }

    [Fact]
    public void Parse_tolerates_crlf_and_key_case()
    {
        Assert.Equal(("x", "y"), CommitTrailers.Parse("Subject\r\n\r\ncapataz-task: x\r\nCAPATAZ-SUBTASK: y\r\n"));
    }
}
