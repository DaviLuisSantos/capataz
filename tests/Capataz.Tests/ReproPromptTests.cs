using Capataz.Core.Jobs;
using Xunit;

namespace Capataz.Tests;

public class ReproPromptTests
{
    private static SubtaskRunRequest Req(bool repro) =>
        new("job", new Subtask("s1", "Fix", "Fix the bug", [], [], "ok", "dsh"), "repo", "Fix it", "HEAD", "abc", "branch", [], null, 60, ReproTest: repro);

    [Fact]
    public void SubtaskPrompt_WithReproTest_HasSection()
    {
        var p = SubtaskPrompt.Build(Req(true));
        Assert.Contains("## Bug fix: reproduce first", p);
    }

    [Fact]
    public void SubtaskPrompt_WithoutReproTest_HasNoSection()
    {
        Assert.DoesNotContain("reproduce first", SubtaskPrompt.Build(Req(false)));
    }

    [Fact]
    public void LeadPrompt_ReproTest_KeepsTestWithFix()
    {
        var with = LeadPrompt.Build(new LeadRequest("r", "do it", ["dsh"], null, null, ReproTest: true));
        var without = LeadPrompt.Build(new LeadRequest("r", "do it", ["dsh"], null, null));
        Assert.Contains("SAME subtask", with);
        Assert.DoesNotContain("SAME subtask", without);
    }
}
