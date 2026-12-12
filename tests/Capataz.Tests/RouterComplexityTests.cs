using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

/// <summary>The router estimates the complexity of the request (schema, prompt and parse).</summary>
public sealed class RouterComplexityTests
{
    private static IReadOnlyList<WorkerEntry> Candidates() =>
        [WorkerDefaults.Resolve("claude", new CapatazOptions())];

    private static string Output(string? complexity)
    {
        var inner = new Dictionary<string, object?>
        {
            ["question"] = false, ["worker"] = "claude", ["plan"] = false, ["confident"] = true, ["reason"] = "r",
        };
        if (complexity is not null)
            inner["complexity"] = complexity;
        return JsonSerializer.Serialize(new { structured_output = inner });
    }

    [Fact]
    public void Schema_HasOptionalComplexityEnum()
    {
        using var doc = JsonDocument.Parse(ClaudeRouter.Schema(Candidates()));
        var prop = doc.RootElement.GetProperty("properties").GetProperty("complexity");
        var values = prop.GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(Complexities.All, values);
        Assert.DoesNotContain(doc.RootElement.GetProperty("required").EnumerateArray(), e => e.GetString() == "complexity");
    }

    [Theory]
    [InlineData("trivial")]
    [InlineData("simple")]
    [InlineData("moderate")]
    [InlineData("complex")]
    public void Parse_ValidComplexity_IsFilled(string value)
    {
        var decision = ClaudeRouter.Parse(Output(value), 0, Candidates(), out _);
        Assert.NotNull(decision);
        Assert.Equal(value, decision!.Complexity);
    }

    [Theory]
    [InlineData("gigantic")]
    [InlineData("")]
    [InlineData(null)]
    public void Parse_InvalidOrMissingComplexity_IsNull(string? value)
    {
        var decision = ClaudeRouter.Parse(Output(value), 0, Candidates(), out _);
        Assert.NotNull(decision);
        Assert.Null(decision!.Complexity);
    }

    [Fact]
    public void Prompt_MentionsEveryLevel()
    {
        var prompt = ClaudeRouter.BuildPrompt(new RouteRequest("fix it", "/r", ["claude"], false), Candidates());
        Assert.Contains("complexity:", prompt);
        foreach (var level in Complexities.All)
            Assert.Contains(level, prompt);
    }
}
