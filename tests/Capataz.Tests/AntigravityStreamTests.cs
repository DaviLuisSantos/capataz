using Capataz.Core.Workers;

namespace Capataz.Tests;

public class AntigravityStreamTests
{
    private static string[] Fixture(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", name));

    [Fact]
    public void Parse_SonnetEdit_GivesFinalTextAndTokensWithCache()
    {
        var run = AntigravityStream.Parse(Fixture("agy-sonnet-edit.ndjson"));

        Assert.Contains("b.txt", run.FinalText);
        Assert.Equal("SUCCESS", run.Status);
        Assert.Equal("7bd4835b-1e4a-4793-9b7b-d7532d8ab8f5", run.ConversationId);
        Assert.Equal(1, run.Turns);
        Assert.NotNull(run.Tokens);
        Assert.Equal(29636, run.Tokens!.CachedInputTokens);
        Assert.Equal(15736 + 29636, run.Tokens.InputTokens);
        Assert.Equal(377, run.Tokens.OutputTokens);
    }

    [Fact]
    public void Parse_PlanQuestion_GivesResponse()
    {
        var run = AntigravityStream.Parse(Fixture("agy-plan-question.ndjson"));
        Assert.Equal("alpha\n", run.FinalText);
    }

    [Fact]
    public void Parse_WithoutResult_SumsSteps()
    {
        var lines = Fixture("agy-sonnet-edit.ndjson").Where(l => !l.Contains("\"event\":\"result\"")).ToArray();
        var run = AntigravityStream.Parse(lines);
        Assert.Null(run.FinalText);
        Assert.True(run.Tokens!.OutputTokens > 0);
    }

    [Theory]
    [InlineData("cache_write_tokens")]
    [InlineData("cache_creation_tokens")]
    public void Parse_ReadsCacheWriteTokens(string property)
    {
        var line = "{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"x\",\"usage\":{\"input_tokens\":10,\"output_tokens\":1,\""
            + property + "\":7}}}";
        Assert.Equal(7, AntigravityStream.Parse([line]).Tokens!.CacheWriteInputTokens);
    }

    [Theory]
    [InlineData("{\"event\":\"result\",\"result\":{}}", true)]
    [InlineData("{\"event\": \"init\", \"init\": {}}", true)]
    [InlineData("{\"type\":\"result\"}", false)]
    [InlineData("plain text", false)]
    [InlineData("{broken \"event\"", false)]
    public void IsStreamJson_RecognizesEvents(string line, bool expected) =>
        Assert.Equal(expected, AntigravityStream.IsStreamJson(line));
}
