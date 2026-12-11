using System.Text.Json;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class WorkerActivityParserTests
{
    private static string ToolCall(string tool, object input) =>
        JsonSerializer.Serialize(new { type = "tool_call", callId = "c", tool, input });

    [Fact]
    public void The_fixture_yields_one_activity_per_tool_call()
    {
        var parser = new WorkerActivityParser();

        var activities = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dsh-sample.jsonl"))
            .Select(parser.Feed)
            .OfType<WorkerActivity>()
            .ToList();

        Assert.Equal(new WorkerActivity(1, "glob", "**/*.cs", null, null), Assert.Single(activities) with { Input = null });
    }

    [Fact]
    public void The_step_is_the_last_step_start_seen()
    {
        var parser = new WorkerActivityParser();
        var call = ToolCall("read", new { file_path = "a.cs" });

        Assert.Null(parser.Feed(call)!.Step);
        Assert.Null(parser.Feed("""{"type":"status","phase":"step_start","turn":1,"step":12}"""));
        Assert.Null(parser.Feed("""{"type":"status","phase":"step_end","turn":1,"step":13}"""));
        Assert.Equal(new WorkerActivity(12, "read", "a.cs", null, null), parser.Feed(call)! with { Input = null });
    }

    [Fact]
    public void Target_scope_and_description_come_from_the_input()
    {
        var parser = new WorkerActivityParser();

        Assert.Equal(new WorkerActivity(null, "grep", "TODO", "src", null),
            parser.Feed(ToolCall("grep", new { pattern = "TODO", path = "src" }))! with { Input = null });
        Assert.Equal(new WorkerActivity(null, "pwsh", "git log -1", null, "Shows the last commit"),
            parser.Feed(ToolCall("pwsh", new { command = "git log -1\r\ngit status", description = "Shows the last commit" }))! with { Input = null });
    }

    [Fact]
    public void A_long_command_is_cut_at_120_characters()
    {
        var activity = new WorkerActivityParser().Feed(ToolCall("bash", new { command = new string('x', 300) }));

        Assert.Equal(new string('x', 120), activity!.Target);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[1,2]")]
    [InlineData("""{"type":"text","text":"hi"}""")]
    [InlineData("""{"type":"tool_result","callId":"c1","status":"completed"}""")]
    [InlineData("""{"type":"tool_call","callId":"c1"}""")]
    public void Anything_else_is_ignored(string line) =>
        Assert.Null(new WorkerActivityParser().Feed(line));

    [Fact]
    public void Two_edits_of_one_file_with_different_text_have_different_inputs()
    {
        var parser = new WorkerActivityParser();
        var first = parser.Feed(ToolCall("edit", new { file_path = "a.cs", old_string = "x", new_string = "y" }))!;
        var second = parser.Feed(ToolCall("edit", new { file_path = "a.cs", old_string = "y", new_string = "z" }))!;
        var again = parser.Feed(ToolCall("edit", new { file_path = "a.cs", old_string = "y", new_string = "z" }))!;

        Assert.NotNull(first.Input);
        Assert.NotEqual(first.Input, second.Input);
        Assert.Equal(second.Input, again.Input);
    }

    [Fact]
    public void The_input_hash_is_not_sent_to_clients() =>
        Assert.DoesNotContain("Input", System.Text.Json.JsonSerializer.Serialize(
            new WorkerActivity(1, "Edit", "a.cs", null, null, "abc")));

    [Fact]
    public void A_tool_call_without_input_keeps_the_tool_name() =>
        Assert.Equal(new WorkerActivity(null, "todo", null, null, null),
            new WorkerActivityParser().Feed("""{"type":"tool_call","tool":"todo"}"""));
}
