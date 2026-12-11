using Capataz.Core;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class ActivityFormatsTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", name);

    private static List<WorkerActivity> Parse(string name)
    {
        var parser = new WorkerActivityParser();
        return File.ReadLines(Fixture(name)).Select(parser.Feed).OfType<WorkerActivity>().ToList();
    }

    [Theory]
    [InlineData("codex-exec.jsonl")]
    [InlineData("claude-stream.ndjson")]
    [InlineData("agy-gemini-edit.ndjson")]
    [InlineData("agy-sonnet-edit.ndjson")]
    [InlineData("agy-plan-question.ndjson")]
    [InlineData("codex-appserver.jsonl")]
    public void Each_fixture_yields_at_least_one_activity(string fixture)
    {
        Assert.NotEmpty(Parse(fixture));
    }

    [Fact]
    public void Codex_exec_reports_the_command_once_when_it_starts()
    {
        var activity = Assert.Single(Parse("codex-exec.jsonl"));
        Assert.Equal("command_execution", activity.Tool);
        Assert.NotNull(activity.Target);
    }

    [Fact]
    public void Claude_stream_reports_tool_use_blocks_only()
    {
        var activities = Parse("claude-stream.ndjson");
        Assert.Contains(activities, a => a.Tool == "Read" && a.Target!.EndsWith("a.txt"));
        Assert.DoesNotContain(activities, a => a.Tool == "thinking");
    }

    [Fact]
    public void Agy_reports_active_tool_steps_with_their_path()
    {
        var activities = Parse("agy-sonnet-edit.ndjson");
        Assert.Contains(activities, a => a.Tool == "read_file" && a.Target!.EndsWith("a.txt"));
    }

    [Fact]
    public void Agy_ignores_agent_response_deltas_and_done_tool_steps()
    {
        var parser = new WorkerActivityParser();
        Assert.Null(parser.Feed("""{"event":"step_update","step_update":{"step_index":7,"state":"ACTIVE","step_type":"agent_response","text_delta":"x"}}"""));
        Assert.Null(parser.Feed("""{"event":"step_update","step_update":{"step_index":2,"state":"DONE","step_type":"tool","tool_name":"read_file"}}"""));
    }

    [Fact]
    public void Agy_repeated_active_updates_of_one_step_give_one_activity()
    {
        var parser = new WorkerActivityParser();
        const string line = """{"event":"step_update","step_update":{"step_index":3,"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"parameters":{"Path":"a.txt"}}}}""";
        Assert.NotNull(parser.Feed(line));
        Assert.Null(parser.Feed(line));
        Assert.Null(parser.Feed(line));
        Assert.Null(parser.Feed(line));
        Assert.NotNull(parser.Feed(line.Replace("\"step_index\":3", "\"step_index\":4")));
    }

    [Fact]
    public void Agy_without_step_index_dedups_by_tool_and_target()
    {
        var parser = new WorkerActivityParser();
        const string line = """{"event":"step_update","step_update":{"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"parameters":{"Path":"a.txt"}}}}""";
        Assert.NotNull(parser.Feed(line));
        Assert.Null(parser.Feed(line));
        Assert.NotNull(parser.Feed(line.Replace("a.txt", "b.txt")));
    }

    [Fact]
    public void Codex_app_server_reports_command_and_file_change_items()
    {
        var parser = new WorkerActivityParser();
        var file = parser.Feed("""{"method":"item/started","params":{"item":{"type":"fileChange","id":"x","changes":[{"path":"b.txt","kind":"add"}]}}}""");
        Assert.Equal(new WorkerActivity(null, "file_change", "b.txt", null, null), file! with { Input = null });
        Assert.Null(parser.Feed("""{"method":"item/started","params":{"item":{"type":"agentMessage","id":"y"}}}"""));
    }

    [Fact]
    public void Repeated_claude_tool_use_trips_the_stuck_detector()
    {
        var line = File.ReadLines(Fixture("claude-stream.ndjson")).First(l => l.Contains("\"tool_use\""));
        var parser = new WorkerActivityParser();
        var detector = new StuckDetector(new StuckDetectionOptions { RepeatToolThreshold = 4 });
        string? tripped = null;
        for (var i = 0; i < 4; i++)
            tripped = detector.FeedActivity(parser.Feed(line)!);
        Assert.NotNull(tripped);
    }

    [Fact]
    public void Alternating_agy_tools_trip_the_ping_pong_detector()
    {
        var parser = new WorkerActivityParser();
        var detector = new StuckDetector(new StuckDetectionOptions { PingPongWindow = 6, RepeatToolThreshold = 0 });
        string ReadLine(string t) => $$$$$"""{"event":"step_update","step_update":{"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"parameters":{"Path":"{{{{{t}}}}}"}}}}""";
        string? tripped = null;
        for (var i = 0; i < 6; i++)
            tripped = detector.FeedActivity(parser.Feed(ReadLine(i % 2 == 0 ? "A" : "B"))!);
        Assert.NotNull(tripped);
    }
}
