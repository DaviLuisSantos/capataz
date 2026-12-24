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

    [Fact]
    public void A_lead_without_tools_is_never_told_to_look_into_the_repository()
    {
        var request = Lead("- codex: 79% used", "THE JOB");
        var p = LeadPrompt.Build(request with { NoTools = true });

        foreach (var order in new[] { "Inspect the repository", "search for", "search before", "search first", "open only files", "belongs to planning" })
        {
            Assert.DoesNotContain(order, p);
            Assert.Contains(order, LeadPrompt.Build(request));
        }
        Assert.Contains("You have no tools", p);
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

    private const string MemoryLines = "- evite: mexer em Generated.cs\n- confirmado: dotnet test roda em 20s";

    [Fact]
    public void Repository_memory_in_the_lead_prompt_comes_after_the_header_and_leaves_the_stable_prefix_alone()
    {
        var plain = LeadPrompt.Build(Lead("- codex: 79% used", "THE JOB", "THE ERROR"));
        var withMemory = LeadPrompt.Build(Lead("- codex: 79% used", "THE JOB", "THE ERROR") with { Memory = MemoryLines });

        Assert.Equal(StablePrefix(plain), StablePrefix(withMemory));
        var header = withMemory.IndexOf("Job-specific constraints:", StringComparison.Ordinal);
        var memory = withMemory.IndexOf("- evite: mexer em Generated.cs", StringComparison.Ordinal);
        Assert.True(header > withMemory.IndexOf(Map, StringComparison.Ordinal));
        Assert.True(memory > header);
        Assert.True(memory < withMemory.IndexOf("THE JOB", StringComparison.Ordinal));
        Assert.True(memory < withMemory.IndexOf("THE ERROR", StringComparison.Ordinal));
        Assert.DoesNotContain("Repository memory", plain);
    }

    [Fact]
    public void Repository_memory_in_a_subtask_prompt_sits_next_to_the_conversation()
    {
        SubtaskRunRequest Request(bool question, string? memory) => new(
            "job", new Subtask("main", "Do", "Do it", [], [], "done", "fake"), "repo", "THE JOB", "HEAD", "abc", "branch",
            [], null, 60, Question: question, RepoMap: Map, Context: "Q: one", Memory: memory);

        var change = SubtaskPrompt.Build(Request(false, MemoryLines));
        Assert.True(change.IndexOf("## Earlier conversation", StringComparison.Ordinal) < change.IndexOf("## Repository memory", StringComparison.Ordinal));
        Assert.True(change.IndexOf("## Repository memory", StringComparison.Ordinal) < change.IndexOf("## Overall job", StringComparison.Ordinal));
        Assert.Contains("- confirmado: dotnet test roda em 20s", change);

        var question = SubtaskPrompt.Build(Request(true, MemoryLines));
        Assert.True(question.IndexOf(Map, StringComparison.Ordinal) < question.IndexOf("## Repository memory", StringComparison.Ordinal));
        Assert.True(question.IndexOf("## Repository memory", StringComparison.Ordinal) < question.IndexOf("## Question", StringComparison.Ordinal));

        var without = SubtaskPrompt.Build(Request(false, null));
        Assert.DoesNotContain("## Repository memory", without);
        Assert.DoesNotContain("MEMORY:", without);
        Assert.Contains("MEMORY:", change);
        Assert.Contains("MEMORY:", question);
        Assert.DoesNotContain("MEMORY:", LeadPrompt.Build(Lead(null) with { Memory = MemoryLines }));
        Assert.Equal(
            StablePrefix(SubtaskPrompt.Build(Request(true, null))),
            StablePrefix(question));
    }
}
