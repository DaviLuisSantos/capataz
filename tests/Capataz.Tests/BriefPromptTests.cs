using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class BriefPromptTests
{
    private static SubtaskRunRequest Req(Subtask s, string? build = "dotnet build", int timeout = 600, string? handoff = null, bool question = false) =>
        new("job", s, "repo", "do the job", "main", "abc", "br", [], build, timeout, Question: question, Handoff: handoff);

    private static Subtask Sub(IReadOnlyList<string>? decisions = null, IReadOnlyList<string>? files = null) =>
        new("A", "Title", "Desc", files ?? ["src/a.cs"], [], "it works", "dsh", Decisions: decisions);

    [Fact]
    public void Full_brief_has_every_section()
    {
        var p = SubtaskPrompt.Build(Req(Sub(["use Foo"]), handoff: "## Scout handoff\nfiles: x"));
        Assert.Contains("## Decisions already made", p);
        Assert.Contains("- use Foo", p);
        Assert.Contains("Edit ONLY these files; if another file is needed, stop and say which", p);
        Assert.Contains("dotnet build", p);
        Assert.Contains("finish criterion", p);
        Assert.Contains("10 minutes", p);
        Assert.Contains("at most 5 lines", p);
        Assert.Contains("## Scout handoff", p);
    }

    [Fact]
    public void A_file_list_guessed_by_the_lead_is_a_start_and_not_a_limit()
    {
        var guessed = LeadPlanParser.FromJson(
            """{"subtasks":[{"id":"A","title":"T","description":"D","files":["src/a.cs"],"dependsOn":[],"acceptance":"ok","worker":"dsh"}]}""",
            new LeadUsage(null, 0m, 0, null, false, null, "gemini"), blind: true).Plan!.Subtasks[0];
        var p = SubtaskPrompt.Build(Req(guessed) with { OthersFiles = ["src/b.cs"] });

        Assert.DoesNotContain("Edit ONLY these files", p);
        Assert.Contains("edit every file this subtask needs", p);
        Assert.Contains("These belong to other subtasks, do not edit them; if one is needed, stop and say which.", p);
        Assert.Contains("- src/b.cs", p);
        Assert.DoesNotContain("not in your list", SubtaskPrompt.Build(Req(guessed) with { Swarm = true }));
    }

    [Fact]
    public void Optional_sections_are_absent_when_not_in_the_request()
    {
        var p = SubtaskPrompt.Build(Req(Sub(), build: null, timeout: 0));
        Assert.DoesNotContain("Decisions already made", p);
        Assert.DoesNotContain("Verification command", p);
        Assert.DoesNotContain("Time limit", p);
        Assert.DoesNotContain("Scout handoff", p);
    }

    [Fact]
    public void Question_prompt_has_no_write_brief()
    {
        var p = SubtaskPrompt.Build(Req(Sub(["x"]), handoff: "H", question: true));
        Assert.DoesNotContain("Decisions already made", p);
        Assert.DoesNotContain("Edit ONLY", p);
        Assert.DoesNotContain("at most 5 lines", p);
    }

    [Fact]
    public void The_packet_is_placed_after_the_file_list()
    {
        var p = SubtaskPrompt.Build(Req(Sub()) with { ContextPacket = "### src/a.cs\n1| class A;" });
        var files = p.IndexOf("## Files to create or edit", StringComparison.Ordinal);
        var packet = p.IndexOf("## Files already read for you", StringComparison.Ordinal);
        var verification = p.IndexOf("## Verification command", StringComparison.Ordinal);
        Assert.True(files >= 0 && files < packet && packet < verification);
        Assert.Contains("1| class A;", p);
        Assert.DoesNotContain("Files already read for you", SubtaskPrompt.Build(Req(Sub())));
    }

    [Fact]
    public void Lead_prefix_carries_the_effort_rules_before_the_dynamic_header()
    {
        var p = LeadPrompt.Build(new LeadRequest("r", "do it", ["dsh"], null, null));
        var header = p.IndexOf(LeadPrompt.DynamicSectionHeader, StringComparison.Ordinal);
        foreach (var rule in new[] { "\"decisions\"", "closed list", "ONE subtask", "Effort rules" })
        {
            var i = p.IndexOf(rule, StringComparison.Ordinal);
            Assert.True(i >= 0 && i < header, rule);
        }
    }
}
