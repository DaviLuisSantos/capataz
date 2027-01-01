using Capataz.Core.Workers;

namespace Capataz.Tests;

public class StreamRepetitionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(2048)]
    public void Reassembles_three_blocks_across_delta_boundaries_and_ring_wrap(int size)
    {
        var detector = new StreamRepetition(true);
        var prefix = string.Join(',', Enumerable.Range(0, 2800));
        var block = string.Join('-', Enumerable.Range(4000, 73));
        Assert.False(detector.Stop(prefix));
        var text = string.Concat(Enumerable.Repeat(block, 3));
        var chunks = text.Chunk(size).ToList();
        for (var i = 0; i < chunks.Count; i++)
            Assert.Equal(i == chunks.Count - 1, detector.Stop(new string(chunks[i])));
    }

    [Fact]
    public void Observation_does_not_cut_output_and_distinct_rows_are_not_loops()
    {
        var observe = new StreamRepetition(false);
        Assert.False(observe.Stop(new string('x', 800)));
        Assert.True(observe.Detected);
        var active = new StreamRepetition(true);
        for (var i = 0; i < 500; i++)
            Assert.False(active.Stop($"| row {i} | successfully completed |\n"));
        Assert.False(active.Detected);
    }

    [Fact]
    public void Reordered_arguments_match_but_pages_and_render_progress_do_not()
    {
        var parser = new WorkerActivityParser();
        var detector = new StuckDetector();
        WorkerActivity Read(string input, int progress) => parser.Feed(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "tool_use",
                part = new { tool = "read", state = new { input = System.Text.Json.JsonSerializer.Deserialize<object>(input), output = $"{progress}%" } },
            }))!;
        Assert.Equal(Read("""{"a":1,"b":2}""", 0).Input, Read("""{"b":2,"a":1}""", 0).Input);
        for (var i = 0; i < 30; i++)
            Assert.Null(detector.FeedActivity(Read("{}", i)));
        for (var i = 0; i < 30; i++)
            Assert.Null(detector.FeedActivity(Read(System.Text.Json.JsonSerializer.Serialize(new { page = i }), 100)));
    }
}
