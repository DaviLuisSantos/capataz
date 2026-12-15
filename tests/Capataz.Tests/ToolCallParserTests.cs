using Capataz.Core;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class ToolCallParserTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static List<ToolCallSignal> Parse(string name)
    {
        var parser = new ToolCallParser();
        return File.ReadLines(Fixture(name)).SelectMany(parser.Feed).ToList();
    }

    private static List<ToolCallSignal> Feed(ToolCallParser parser, params string[] lines) =>
        lines.SelectMany(parser.Feed).ToList();

    private static void AssertPaired(List<ToolCallSignal> signals, int calls)
    {
        var starts = signals.Where(s => !s.Ended).ToList();
        var ends = signals.Where(s => s.Ended).ToList();
        Assert.Equal(calls, starts.Count);
        Assert.Equal(calls, ends.Count);
        Assert.Equal(starts.Select(s => s.CallId).Order(), ends.Select(s => s.CallId).Order());
        Assert.Equal(calls, signals.Select(s => s.CallId).Distinct().Count());
    }

    [Fact]
    public void Dsh_sample_gives_a_start_and_an_end_for_the_glob()
    {
        var signals = Parse("dsh-sample.jsonl");
        AssertPaired(signals, 1);
        var start = signals[0];
        Assert.False(start.Ended);
        Assert.Equal("c1", start.CallId);
        Assert.Equal("glob", start.Tool);
        Assert.Equal(ToolCallKind.Search, start.Kind);
        Assert.Equal("**/*.cs", start.Target);
        Assert.True(signals[1].Ended);
        Assert.True(signals[1].Succeeded);
        Assert.Equal("glob", signals[1].Tool);
    }

    [Fact]
    public void Dsh_failed_result_carries_the_error()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"type":"tool_call","callId":"c9","tool":"bash","input":{"command":"dotnet test\necho done"}}""",
            """{"type":"tool_result","callId":"c9","status":"failed","result":"Build failed\nsecond line"}""");
        Assert.Equal(ToolCallKind.Command, signals[0].Kind);
        Assert.Equal("dotnet test", signals[0].Target);
        Assert.False(signals[1].Succeeded);
        Assert.Equal("Build failed", signals[1].Error);
    }

    [Fact]
    public void Dsh_call_without_an_id_gets_a_generated_one_and_its_end_without_id_is_ignored()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"type":"tool_call","tool":"read","input":{"file_path":"a.cs"}}""",
            """{"type":"tool_call","tool":"read","input":{"file_path":"b.cs"}}""",
            """{"type":"tool_result","status":"completed"}""");
        Assert.Equal(2, signals.Count);
        Assert.NotEqual(signals[0].CallId, signals[1].CallId);
        Assert.All(signals, s => Assert.False(string.IsNullOrEmpty(s.CallId)));
    }

    [Fact]
    public void An_end_without_a_known_start_is_ignored_unless_the_line_names_the_tool()
    {
        var parser = new ToolCallParser();
        Assert.Empty(Feed(parser, """{"type":"tool_result","callId":"zz","status":"completed","result":"x"}"""));
        var full = Feed(parser,
            """{"type":"tool_result","callId":"yy","tool":"read","status":"completed","input":{"file_path":"a.cs"}}""");
        var end = Assert.Single(full);
        Assert.True(end.Ended);
        Assert.Equal("a.cs", end.Target);
    }

    [Fact]
    public void Structured_output_is_ignored()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"StructuredOutput","input":{"a":1}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""");
        Assert.Empty(signals);
        Assert.Empty(Parse("cli/claude-plan-stream.jsonl"));
    }

    [Fact]
    public void Claude_two_tool_use_blocks_in_one_message_give_two_starts()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"type":"assistant","message":{"content":[{"type":"text","text":"x"},{"type":"tool_use","id":"t1","name":"Read","input":{"file_path":"src/A.cs"}},{"type":"tool_use","id":"t2","name":"Grep","input":{"pattern":"Foo","path":"src"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t2","content":"hit"},{"type":"tool_result","tool_use_id":"t1","content":[{"type":"text","text":"Permission denied\nmore"}],"is_error":true}]}}""");
        Assert.Equal(4, signals.Count);
        Assert.Equal(["t1", "t2"], signals.Where(s => !s.Ended).Select(s => s.CallId));
        Assert.Equal(ToolCallKind.Read, signals[0].Kind);
        Assert.Equal("src/A.cs", signals[0].Target);
        Assert.Equal("Foo", signals[1].Target);
        Assert.Equal("src", signals[1].Scope);
        var grepEnd = signals[2];
        Assert.Equal("t2", grepEnd.CallId);
        Assert.True(grepEnd.Succeeded);
        Assert.Equal("Grep", grepEnd.Tool);
        var readEnd = signals[3];
        Assert.False(readEnd.Succeeded);
        Assert.Equal("Permission denied", readEnd.Error);
    }

    [Fact]
    public void Claude_repeated_assistant_line_does_not_start_the_call_twice()
    {
        var parser = new ToolCallParser();
        const string line = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Read","input":{"file_path":"a"}}]}}""";
        Assert.Single(Feed(parser, line, line));
    }

    [Fact]
    public void Claude_stream_fixture_pairs_each_call()
    {
        var signals = Parse("cli/claude-stream.ndjson");
        AssertPaired(signals, 4);
        var read = signals.First(s => s.Tool == "Read" && !s.Ended);
        Assert.EndsWith("a.txt", read.Target);
        Assert.True(signals.Single(s => s.Ended && s.CallId == read.CallId).Succeeded);
        var failed = signals.Where(s => s.Ended && s.Succeeded == false).ToList();
        Assert.Equal(2, failed.Count);
        Assert.All(failed, f =>
        {
            Assert.Equal(ToolCallKind.Command, f.Kind);
            Assert.Equal("Command contains subexpressions $()", f.Error);
        });
    }

    [Fact]
    public void Codex_exec_sample_pairs_command_and_file_change()
    {
        var signals = Parse("codex-sample.jsonl");
        AssertPaired(signals, 2);
        var command = signals.Single(s => s.Ended && s.Tool == "command_execution");
        Assert.False(command.Succeeded);
        Assert.Equal(1, command.ExitCode);
        Assert.Equal("Failed: 4", command.Error);
        Assert.Equal("dotnet test", command.Target);
        var change = signals.Single(s => s.Ended && s.Tool == "file_change");
        Assert.True(change.Succeeded);
        Assert.Equal(ToolCallKind.Edit, change.Kind);
        Assert.Equal("src/Slugs/Slug.cs", change.Target);
    }

    [Fact]
    public void Codex_exec_fixture_pairs_the_command()
    {
        var signals = Parse("cli/codex-exec.jsonl");
        AssertPaired(signals, 1);
        var end = signals.Single(s => s.Ended);
        Assert.True(end.Succeeded);
        Assert.Equal(0, end.ExitCode);
        Assert.Equal(ToolCallKind.Command, end.Kind);
    }

    [Fact]
    public void Codex_appserver_fixture_pairs_the_command_and_the_file_change()
    {
        var signals = Parse("cli/codex-appserver.jsonl");
        Assert.NotEmpty(signals);
        AssertPaired(signals, signals.Count(s => !s.Ended));
        Assert.Contains(signals, s => s.Ended && s.Tool == "command_execution" && s.Succeeded == true && s.ExitCode == 0);
        Assert.DoesNotContain(signals, s => s.Tool is "userMessage" or "agentMessage");
    }

    [Fact]
    public void Codex_appserver_failed_command_has_exit_code_and_error()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"method":"item/started","params":{"item":{"type":"commandExecution","id":"e1","command":"npm test","status":"inProgress","exitCode":null}}}""",
            """{"method":"item/completed","params":{"item":{"type":"commandExecution","id":"e1","command":"npm test","status":"completed","aggregatedOutput":"x\nfail here\n","exitCode":2}}}""");
        Assert.Equal(2, signals.Count);
        Assert.False(signals[1].Succeeded);
        Assert.Equal(2, signals[1].ExitCode);
        Assert.Equal("fail here", signals[1].Error);
    }

    [Fact]
    public void Codex_completed_without_a_start_is_a_whole_call()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"type":"item.completed","item":{"id":"i1","type":"file_change","changes":[{"path":"a.cs","kind":"update"}],"status":"completed"}}""");
        var end = Assert.Single(signals);
        Assert.True(end.Ended);
        Assert.Equal("a.cs", end.Target);
        Assert.True(end.Succeeded);
    }

    [Theory]
    [InlineData("cli/agy-gemini-edit.ndjson", 3)]
    [InlineData("cli/agy-sonnet-edit.ndjson", 3)]
    [InlineData("cli/agy-plan-question.ndjson", 1)]
    public void Antigravity_fixtures_pair_each_tool_step(string fixture, int calls)
    {
        var signals = Parse(fixture);
        AssertPaired(signals, calls);
        Assert.Contains(signals, s => s.Tool == "read_file" && s.Kind == ToolCallKind.Read && s.Target!.EndsWith("a.txt"));
    }

    [Fact]
    public void Antigravity_active_repeats_give_one_start_and_a_nonzero_exit_is_an_error()
    {
        var parser = new ToolCallParser();
        const string active = """{"event":"step_update","step_update":{"step_index":6,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"git status"}}}}""";
        var signals = Feed(parser, active, active,
            """{"event":"step_update","step_update":{"step_index":6,"state":"DONE","step_type":"tool","tool_name":"run_command","tool_info":{"parameters":{"CommandLine":"git status"},"output":"Command exited with code 128.\n\nCommand output:\nfatal: not a repo\n"}}}""");
        Assert.Equal(2, signals.Count);
        Assert.Equal("git status", signals[0].Target);
        Assert.False(signals[1].Succeeded);
        Assert.Equal(128, signals[1].ExitCode);
        Assert.Equal("fatal: not a repo", signals[1].Error);
    }

    [Fact]
    public void Antigravity_error_state_reports_the_message()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"event":"step_update","step_update":{"step_index":3,"state":"ACTIVE","step_type":"tool","tool_name":"write_file","tool_info":{"parameters":{"Path":"b.txt"}}}}""",
            """{"event":"step_update","step_update":{"step_index":3,"state":"ERROR","step_type":"tool","tool_name":"write_file","tool_info":{"parameters":{"Path":"b.txt"},"error":{"message":"read only"}}}}""");
        Assert.Equal(ToolCallKind.Edit, signals[0].Kind);
        Assert.Equal("b.txt", signals[0].Target);
        Assert.False(signals[1].Succeeded);
        Assert.Equal("read only", signals[1].Error);
    }

    [Fact]
    public void Antigravity_ignores_agent_response_steps()
    {
        var parser = new ToolCallParser();
        Assert.Empty(Feed(parser,
            """{"event":"step_update","step_update":{"step_index":7,"state":"ACTIVE","step_type":"agent_response","text_delta":"x"}}"""));
    }

    [Fact]
    public void OpenCode_reports_only_the_end()
    {
        var parser = new ToolCallParser();
        var ok = Assert.Single(Feed(parser,
            """{"type":"tool_use","part":{"type":"tool","tool":"read","callID":"o1","state":{"status":"completed","input":{"filePath":"C:\\repo\\src\\Job.tsx"}}}}"""));
        Assert.True(ok.Ended);
        Assert.True(ok.Succeeded);
        Assert.Equal("o1", ok.CallId);
        Assert.Equal(ToolCallKind.Read, ok.Kind);

        var bad = Assert.Single(Feed(parser,
            """{"type":"tool_use","part":{"type":"tool","tool":"bash","state":{"status":"error","input":{"command":"dotnet test\necho done"},"error":"exit 1"}}}"""));
        Assert.False(bad.Succeeded);
        Assert.Equal("exit 1", bad.Error);
        Assert.Equal("dotnet test", bad.Target);
        Assert.False(string.IsNullOrEmpty(bad.CallId));
    }

    [Fact]
    public void Synthetic_acp_and_gemini_lines_open_and_close_a_call()
    {
        var parser = new ToolCallParser();
        var signals = Feed(parser,
            """{"type":"tool_call","callId":"a1","tool":"Read file","kind":"read","input":{"file_path":"src/A.cs","line":3}}""",
            """{"type":"tool_call","callId":"a2","tool":"npm test","kind":"execute","input":{"command":"npm test"}}""",
            """{"type":"tool_call_update","callId":"a1","status":"completed"}""",
            """{"type":"tool_call_update","callId":"a1","status":"completed"}""",
            """{"type":"tool_call_update","callId":"a2","status":"failed","exitCode":1,"error":"tests failed"}""",
            """{"type":"tool_call_update","callId":"a3","status":"completed"}""");
        AssertPaired(signals, 2);
        Assert.Equal(ToolCallKind.Read, signals[0].Kind);
        Assert.Equal(ToolCallKind.Command, signals[1].Kind);
        var failed = signals.Single(s => s.Ended && s.CallId == "a2");
        Assert.False(failed.Succeeded);
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("tests failed", failed.Error);
        Assert.Equal("npm test", failed.Target);
    }

    [Fact]
    public void Gemini_list_files_uses_the_path_as_target()
    {
        var parser = new ToolCallParser();
        var start = Assert.Single(Feed(parser,
            """{"type":"tool_call","callId":"g1","tool":"list_files","input":{"path":"src"}}"""));
        Assert.Equal(ToolCallKind.Search, start.Kind);
        Assert.Equal("src", start.Target);
        Assert.Null(start.Scope);
    }

    [Fact]
    public void Garbage_lines_never_throw_and_give_no_signal()
    {
        var parser = new ToolCallParser();
        Assert.Empty(Feed(parser, "", "not json", "{broken", "[1,2]", """{"type":"tool_call","tool":5}""", """{"type":"text","text":"hi"}"""));
    }

    [Fact]
    public void Target_description_and_error_have_secrets_masked_and_are_capped()
    {
        var parser = new ToolCallParser();
        var long200 = new string('x', 500);
        var signals = Feed(parser,
            """{"type":"tool_call","callId":"s1","tool":"bash","input":{"command":"curl -H 'Authorization: Bearer abcdef123456' -d API_KEY=hunter2 https://x","description":"uses sk-abcdef123456 and ghp_abcdef123456"}}""",
            "{\"type\":\"tool_call\",\"callId\":\"s2\",\"tool\":\"bash\",\"input\":{\"command\":\"" + long200 + "\"}}",
            """{"type":"tool_result","callId":"s1","status":"failed","result":"token=abc123 rejected"}""");
        Assert.DoesNotContain("abcdef123456", signals[0].Target);
        Assert.DoesNotContain("hunter2", signals[0].Target);
        Assert.Contains("Bearer ***", signals[0].Target);
        Assert.DoesNotContain("abcdef123456", signals[0].Description);
        Assert.Equal(200, signals[1].Target!.Length);
        Assert.Equal("token=*** rejected", signals[2].Error);
    }

    [Theory]
    [InlineData("Read", null, ToolCallKind.Read)]
    [InlineData("Grep", null, ToolCallKind.Search)]
    [InlineData("Glob", null, ToolCallKind.Search)]
    [InlineData("Edit", null, ToolCallKind.Edit)]
    [InlineData("MultiEdit", null, ToolCallKind.Edit)]
    [InlineData("write_file", null, ToolCallKind.Edit)]
    [InlineData("file_change", null, ToolCallKind.Edit)]
    [InlineData("Bash", null, ToolCallKind.Command)]
    [InlineData("PowerShell", null, ToolCallKind.Command)]
    [InlineData("run_command", null, ToolCallKind.Command)]
    [InlineData("command_execution", null, ToolCallKind.Command)]
    [InlineData("WebFetch", null, ToolCallKind.Web)]
    [InlineData("WebSearch", null, ToolCallKind.Web)]
    [InlineData("TodoWrite", null, ToolCallKind.Other)]
    [InlineData("whatever", null, ToolCallKind.Other)]
    [InlineData("Read file", "read", ToolCallKind.Read)]
    [InlineData("npm test", "execute", ToolCallKind.Command)]
    [InlineData("Editing a.cs", "edit", ToolCallKind.Edit)]
    [InlineData("Searching", "search", ToolCallKind.Search)]
    [InlineData("Fetching", "fetch", ToolCallKind.Web)]
    [InlineData("thinking", "think", ToolCallKind.Other)]
    public void ToolKinds_classifies_by_name_and_by_acp_kind(string tool, string? acpKind, ToolCallKind expected) =>
        Assert.Equal(expected, ToolKinds.Of(tool, acpKind));

    [Theory]
    [InlineData("curl -H 'Authorization: Bearer abc123def456'", "curl -H 'Authorization: Bearer ***'")]
    [InlineData("export OPENAI_API_KEY=sk-live1234567890 && go", "export OPENAI_API_KEY=*** && go")]
    [InlineData("git push https://ghp_abcdef123456@github.com/x", "git push https://ghp_***@github.com/x")]
    [InlineData("PASSWORD=\"my secret\" run", "PASSWORD=*** run")]
    [InlineData("--client-secret=zzz", "--client-secret=***")]
    [InlineData("nothing to hide", "nothing to hide")]
    public void SecretMask_masks_the_common_shapes(string input, string expected) =>
        Assert.Equal(expected, SecretMask.Apply(input));

    [Fact]
    public void SecretMask_passes_null_and_empty_through()
    {
        Assert.Null(SecretMask.Apply(null));
        Assert.Equal("", SecretMask.Apply(""));
    }
}
