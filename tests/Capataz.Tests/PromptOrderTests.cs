using Capataz.Core.Jobs;

namespace Capataz.Tests;

/// <summary>The stable part of the lead and question prompts comes first, so provider prompt caches can match the prefix.</summary>
public sealed class PromptOrderTests
{
    private const string Map = ".: README.md\nsrc: A.cs, B.cs";

    private static LeadRequest Lead(string? signals, string prompt = "do it", string? previousError = null,
        string? build = null, params string[] workers) =>
        new("r", prompt, workers.Length == 0 ? ["dsh", "codex"] : workers, build, previousError, RepoMap: Map, Signals: signals);

    private static string StablePrefix(string prompt)
    {
        var end = prompt.IndexOf(Map, StringComparison.Ordinal) + Map.Length;
        Assert.True(end >= Map.Length);
        return prompt[..end];
    }

    [Fact]
    public void Leads_with_different_signals_share_the_prefix_up_to_the_end_of_the_repo_map()
    {
        var a = LeadPrompt.Build(Lead("- codex: 79% used", "first job", build: "dotnet build"));
        var b = LeadPrompt.Build(Lead("- claude: 12% used", "another job", "boom", "make", "dsh"));

        Assert.Equal(StablePrefix(a), StablePrefix(b));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Dynamic_parts_come_after_the_map_and_the_previous_error_comes_last()
    {
        var p = LeadPrompt.Build(Lead("- codex: 79% used", "THE JOB", "THE ERROR", "dotnet build"));
        var map = p.IndexOf(Map, StringComparison.Ordinal);

        foreach (var dynamicPart in new[] { "Pick \"worker\" only from", "- codex: 79% used", "dotnet build", "THE JOB", "THE ERROR" })
            Assert.True(p.IndexOf(dynamicPart, StringComparison.Ordinal) > map, dynamicPart);
        Assert.True(p.IndexOf("THE JOB", StringComparison.Ordinal) < p.IndexOf("THE ERROR", StringComparison.Ordinal));
        Assert.True(p.IndexOf("Answer only with the JSON", StringComparison.Ordinal) < map);
    }

    [Theory]
    [InlineData("dsh")]
    [InlineData("codex")]
    public void Conciseness_rules_apply_to_every_worker(string worker)
    {
        var p = LeadPrompt.Build(Lead(null, workers: [worker]));
        Assert.Contains("under 900 characters", p);
        Assert.Contains("write no text between tool calls", p);
        Assert.True(p.IndexOf("under 900 characters", StringComparison.Ordinal) < p.IndexOf(Map, StringComparison.Ordinal));
    }

    [Fact]
    public void A_question_prompt_puts_the_map_before_the_conversation_and_the_question()
    {
        SubtaskRunRequest Request(string question, string? context) => new(
            "job", new Subtask("main", "Ask", "Ask", [], [], "answered", "fake"), "repo", question, "HEAD", "abc", "branch",
            [], null, 60, Question: true, RepoMap: Map, Context: context);

        var a = SubtaskPrompt.Build(Request("Why A?", "Q: one"));
        var b = SubtaskPrompt.Build(Request("Why B?", null));

        Assert.True(a.IndexOf(Map, StringComparison.Ordinal) < a.IndexOf("## Earlier conversation", StringComparison.Ordinal));
        Assert.True(a.IndexOf("## Earlier conversation", StringComparison.Ordinal) < a.IndexOf("## Question", StringComparison.Ordinal));
        Assert.Equal(StablePrefix(a), StablePrefix(b));
    }
}
