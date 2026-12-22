using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class ContractPlanTests
{
    private static Subtask Sub(string id, params string[] files) => new(id, id, id, files, [], "ok", "dsh");

    [Fact]
    public void The_owner_is_the_only_subtask_that_lists_a_contract_file()
    {
        string[] globs = ["DESIGN.md", "timeline.json"];

        Assert.Equal("c", ContractPlan.Owner(new Plan([Sub("c", "design.md", "timeline.json"), Sub("s1", "src/a.tsx")]), globs));
        Assert.Null(ContractPlan.Owner(new Plan([Sub("s1", "src/a.tsx"), Sub("s2", "src/b.tsx")]), globs));
        Assert.Null(ContractPlan.Owner(new Plan([Sub("c", "DESIGN.md"), Sub("s1", "timeline.json")]), globs));
        Assert.Equal("only", ContractPlan.Owner(new Plan([Sub("only", "src/a.tsx")]), globs));
    }

    [Fact]
    public void A_glob_with_folders_matches_a_nested_file()
    {
        Assert.True(ContractPlan.Matches(@".\src\scenes\intro.motion.json", ["**/*.motion.json"]));
        Assert.True(ContractPlan.Matches("narration/takes/voice.wav", ["narration/**"]));
        Assert.False(ContractPlan.Matches("src/narration.tsx", ["narration/**"]));
    }

    [Fact]
    public void An_empty_list_of_globs_matches_nothing()
    {
        // The test file defaults would match this path.
        Assert.False(ContractPlan.Matches("tests/a.cs", []));
    }
}
