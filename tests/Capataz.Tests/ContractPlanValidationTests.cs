using Capataz.Core.Jobs;
using Capataz.Core.Kinds;

namespace Capataz.Tests;

public class ContractPlanValidationTests
{
    private static readonly string[] Workers = ["dsh"];

    private static readonly KindDefinition Motion =
        new("motion", null, null, ["DESIGN.md", "timeline.json"], [], [], null, RequiresContract: true);

    private static Subtask S(string id, string file, params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [file], dependsOn, $"{id} works", "dsh");

    private static PlanValidationResult Run(KindDefinition? kind, params Subtask[] subtasks) =>
        PlanValidator.Validate(new Plan(subtasks), Workers, kind: kind);

    [Fact]
    public void A_motion_plan_without_a_contract_subtask_is_rejected()
    {
        var r = Run(Motion, S("A", "src/a.tsx"), S("B", "src/b.tsx"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("No subtask lists a contract file", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_subtasks_that_list_contract_files_are_rejected()
    {
        var r = Run(Motion, S("A", "DESIGN.md"), S("B", "timeline.json"));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("A (DESIGN.md); B (timeline.json)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_contract_file_repeated_by_a_later_subtask_stays_with_the_first()
    {
        var last = S("B", "src/b.tsx", "A") with { Files = ["src/b.tsx", "timeline.json"] };
        var r = Run(Motion, S("A", "DESIGN.md") with { Files = ["DESIGN.md", "timeline.json"] }, last);
        Assert.True(r.IsValid);
        Assert.Equal(["src/b.tsx"], r.Plan!.Subtasks[1].Files);
    }

    [Fact]
    public void Scenes_grouped_in_one_subtask_are_sent_back_to_the_lead()
    {
        var contract = S("A", "DESIGN.md") with { Files = ["DESIGN.md", "timeline.json"] };
        var r = Run(Motion, contract, S("B", "x", "A") with { Files = ["src/scenes/Um.tsx", "src/scenes/Dois.tsx"] });
        Assert.Contains(r.Errors, e => e.Contains("Subtask B writes 2 scenes", StringComparison.Ordinal));
        Assert.True(Run(Motion, contract, S("B", "src/scenes/Um.tsx", "A"), S("C", "src/scenes/Dois.tsx", "A")).IsValid);
    }

    [Fact]
    public void Every_scene_depends_on_the_contract_after_validation()
    {
        var r = Run(Motion, S("scene-1", "src/a.tsx"), S("contract", "DESIGN.md"), S("scene-2", "src/b.tsx", "contract"));
        Assert.True(r.IsValid);
        Assert.All(r.Plan!.Subtasks.Where(s => s.Id != "contract"), s => Assert.Equal(["contract"], s.DependsOn));
        Assert.Empty(r.Plan.Subtasks[1].DependsOn);
        Assert.Equal([new AddedDependency("scene-1", "contract", "design.md")], r.AddedDependencies);
    }

    [Fact]
    public void An_atomic_motion_plan_is_rejected()
    {
        var r = PlanValidator.Validate(new Plan([S("A", "DESIGN.md")], Atomic: true), Workers, kind: Motion);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("never atomic", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("src/scenes/intro.tsx", true, true)]
    [InlineData("scenes/intro.html", true, true)]
    [InlineData("src/scenes/intro.tsx", false, false)]
    [InlineData("../scenes/intro.tsx", true, false)]
    [InlineData("src/scenes/*.tsx", true, false)]
    [InlineData("src/Root.tsx", true, false)]
    public void Only_existing_isolated_scenes_can_reuse_a_contract(string file, bool timeline, bool valid)
    {
        var result = PlanValidator.Validate(new Plan([S("intro", file)], Atomic: true), Workers,
            fileExists: path => path == file || path == "DESIGN.md" || timeline && path == "timeline.json", kind: Motion);
        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public void A_code_plan_is_validated_as_today()
    {
        var code = Motion with { Name = "code", RequiresContract = false };
        foreach (var kind in new[] { null, code })
        {
            var r = Run(kind, S("A", "src/a.cs"), S("B", "src/b.cs"));
            Assert.True(r.IsValid);
            Assert.Empty(r.AddedDependencies);
            Assert.Empty(r.Plan!.Subtasks[1].DependsOn);
        }
    }
}
