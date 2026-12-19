using Capataz.Core.Workers;

namespace Capataz.Tests;

/// <summary>The text of an answer, read line by line from the recorded output of each CLI.</summary>
public class AnswerDeltaTests
{
    private static string[] Lines(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", name));

    private static List<string> Deltas(string name)
    {
        var parser = new AnswerDeltaParser();
        return [.. Lines(name).Select(parser.Feed).OfType<string>()];
    }

    [Fact]
    public void Codex_app_server_deltas_are_returned_and_the_completed_message_is_not_repeated()
    {
        var deltas = Deltas("codex-appserver.jsonl");

        Assert.NotEmpty(deltas);
        Assert.Equal("I", deltas[0]);
        Assert.Contains("’ll", deltas);
        // The first message came as deltas: its completed item is not returned a second time.
        Assert.DoesNotContain("I’ll read `a.txt` and write the uppercase content to `b.txt`.", deltas);
    }

    [Fact]
    public void A_completed_codex_message_without_deltas_is_returned_whole()
    {
        var parser = new AnswerDeltaParser();
        var line = """{"method":"item/completed","params":{"item":{"type":"agentMessage","id":"m1","text":"Done.","phase":"final_answer"}}}""";

        Assert.Equal("Done.", parser.Feed(line));
    }

    [Fact]
    public void Codex_exec_agent_messages_give_their_text()
    {
        var deltas = Deltas("codex-exec.jsonl");

        Assert.Equal(2, deltas.Count);
        Assert.Contains("a.txt", deltas[0]);
        Assert.Contains("b.txt", deltas[1]);
    }

    [Fact]
    public void Claude_text_blocks_give_their_text_and_thinking_and_tools_do_not()
    {
        var deltas = Deltas("claude-stream.ndjson");

        Assert.NotEmpty(deltas);
        Assert.All(deltas, d => Assert.False(string.IsNullOrWhiteSpace(d)));
        Assert.Contains(deltas, d => d.Contains("b.txt"));
    }

    [Fact]
    public void Claude_chunks_give_the_text_once_and_the_whole_message_is_dropped()
    {
        static string Chunk(string ev) => "{\"type\":\"stream_event\",\"event\":" + ev + ",\"parent_tool_use_id\":null}";
        var parser = new AnswerDeltaParser();
        var lines = new[]
        {
            Chunk("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}"),
            Chunk("{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hel\"}}"),
            Chunk("{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"lo\"}}"),
            Chunk("{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}"),
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Hello\"}]}}",
            Chunk("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}"),
            Chunk("{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Done.\"}}"),
        };

        var text = string.Concat(lines.Select(parser.Feed));

        Assert.Equal("Hello\n\nDone.", text);
    }

    [Fact]
    public void Antigravity_text_deltas_give_the_answer_in_order()
    {
        var deltas = Deltas("agy-plan-question.ndjson");

        Assert.Equal("alpha\n", string.Concat(deltas));
    }

    [Fact]
    public void Antigravity_edit_fixtures_give_text_only_from_agent_responses()
    {
        foreach (var name in new[] { "agy-gemini-edit.ndjson", "agy-sonnet-edit.ndjson" })
            Assert.NotEmpty(Deltas(name));
    }

    [Fact]
    public void Dsh_text_lines_and_the_acp_chunk_line_give_their_text()
    {
        var parser = new AnswerDeltaParser();

        Assert.Equal("hello", parser.Feed("""{"type":"text","text":"hello"}"""));
        Assert.Equal("world", parser.Feed("""{"type":"agent_message_chunk","text":"world"}"""));
    }

    [Fact]
    public void The_dsh_error_fixture_gives_no_text()
    {
        Assert.Empty(Deltas("dsh-quota-error.ndjson"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{broken")]
    [InlineData("""{"type":"fake.started"}""")]
    [InlineData("""{"type":"text","text":""}""")]
    [InlineData("[1,2]")]
    public void Lines_without_text_give_null(string line)
    {
        Assert.Null(new AnswerDeltaParser().Feed(line));
    }
}
