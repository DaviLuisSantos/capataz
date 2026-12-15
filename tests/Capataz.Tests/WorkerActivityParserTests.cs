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

    [Fact]
    public void OpenCode_events_increment_step_and_extract_tool_activities_and_errors()
    {
        var parser = new WorkerActivityParser();
        var tracker = new TrajectoryTracker();

        Assert.Null(parser.Feed("""{"type":"step_start","timestamp":1000}"""));
        var read = parser.Feed("""{"type":"tool_use","part":{"type":"tool","tool":"read","state":{"status":"completed","input":{"filePath":"C:\\repo\\src\\Job.tsx"}}}}""");
        Assert.Equal(new WorkerActivity(1, "read", @"C:\repo\src\Job.tsx", null, null), read! with { Input = null });

        Assert.Null(parser.Feed("""{"type":"step_finish","part":{"reason":"tool-calls"}}"""));
        Assert.Null(parser.Feed("""{"type":"step_start","timestamp":2000}"""));

        var grep = parser.Feed("""{"type":"tool_use","part":{"type":"tool","tool":"grep","state":{"status":"completed","input":{"pattern":"LiveLog","path":"src"}}}}""");
        Assert.Equal(new WorkerActivity(2, "grep", "LiveLog", "src", null), grep! with { Input = null });

        var bash = parser.Feed("""{"type":"tool_use","part":{"type":"tool","tool":"bash","state":{"status":"error","input":{"command":"dotnet test\necho done"},"error":"exit 1"}}}""");
        Assert.Equal(new WorkerActivity(2, "bash", "dotnet test", null, null), bash! with { Input = null });

        var edit1 = parser.Feed("""{"type":"tool_use","part":{"type":"tool","tool":"edit","state":{"status":"completed","input":{"filePath":"src/A.cs","oldString":"a","newString":"b"}}}}""");
        var edit2 = parser.Feed("""{"type":"tool_use","part":{"type":"tool","tool":"edit","state":{"status":"completed","input":{"filePath":"src/A.cs","oldString":"b","newString":"c"}}}}""");
        Assert.NotNull(edit1!.Input);
        Assert.NotEqual(edit1.Input, edit2!.Input);

        Assert.Null(parser.Feed("""{"type":"text","part":{"text":"done"}}"""));

        tracker.FeedActivity(read);
        tracker.FeedActivity(bash);
        tracker.FeedLine("""{"type":"tool_use","part":{"type":"tool","tool":"bash","state":{"status":"error","input":{"command":"dotnet test"},"error":"exit 1"}}}""");
        tracker.FeedActivity(edit1);
        var summary = tracker.Summary();
        Assert.Equal(3, summary.ToolCalls);
        Assert.Equal(1, summary.FileChanges);
        Assert.Equal(1, summary.ToolErrors);
    }
}
