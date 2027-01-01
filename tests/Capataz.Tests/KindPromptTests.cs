using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class KindPromptTests
{
    private static readonly KindDefinition Motion = new KindRegistry().Resolve("motion", null);

    private static readonly LeadRequest Lead =
        new("r", "Make a product video", ["dsh"], null, "the plan was atomic", RepoMap: "index.html");

    private static readonly SubtaskRunRequest Scene = new("j",
        new Subtask("s2", "Intro scene", "Build the intro.", ["scenes/intro.html"], ["s1"], "The title appears.", "dsh"),
        "repo", "Make a product video", "HEAD", "abc", "branch", [], null, 600);

    [Fact]
    public void The_stable_prefix_is_identical_for_every_kind() =>
        Assert.Equal(LeadPrompt.StablePrefix(Lead), LeadPrompt.StablePrefix(Lead with { KindRules = Motion.LeadRules }));

    [Fact]
    public void A_request_without_kind_rules_builds_the_prompt_of_today()
    {
        var lead = LeadPrompt.Build(Lead with { PreviousError = null });
        Assert.Equal(lead, LeadPrompt.Build(Lead with { PreviousError = null, KindRules = null }));
        Assert.EndsWith("Job:" + Environment.NewLine + Lead.Prompt + Environment.NewLine, lead);

        var worker = SubtaskPrompt.Build(Scene);
        Assert.Equal(worker, SubtaskPrompt.Build(Scene with { WorkerRules = null, ContractFiles = null, ContractOwner = false }));
        Assert.EndsWith(WorkerStatus.Instruction + Environment.NewLine + WorkerPrompts.EditOnly, worker);
    }

    [Fact]
    public void A_motion_subtask_carries_the_kind_rules_before_edit_only()
    {
        var scene = Scene with { WorkerRules = Motion.WorkerRules, ContractFiles = Motion.ContractFiles };

        var prompt = SubtaskPrompt.Build(scene);
        var owner = SubtaskPrompt.Build(scene with { ContractOwner = true });

        var rules = prompt.IndexOf("calculateMetadata", StringComparison.Ordinal);
        Assert.True(rules > prompt.IndexOf(WorkerStatus.Instruction, StringComparison.Ordinal));
        Assert.True(prompt.IndexOf("do not edit, rename or delete them: DESIGN.md", StringComparison.Ordinal) > rules);
        Assert.EndsWith(WorkerPrompts.EditOnly, prompt);
        Assert.Contains("calculateMetadata", owner);
        Assert.DoesNotContain("do not edit, rename or delete them", owner);
    }

    [Fact]
    public void Who_reviews_facts_accepts_a_declared_gap_and_is_told_what_it_was_not_shown()
    {
        var document = new KindRegistry().Resolve("document", null);
        var request = new VisualRequest("Um folheto", null, document.VisualRubric!, "sheet.png", [], Unseen: ["the attachment precos.csv"]);

        var prompt = VisualCritic.BuildPrompt(request);

        Assert.Contains("- the attachment precos.csv", prompt);
        Assert.Contains("only the request", VisualCritic.BuildPrompt(request with { Unseen = [] }));
        Assert.DoesNotContain("Not shown to you", VisualCritic.BuildPrompt(request with { Unseen = null }));
        Assert.All([document.VisualRubric!, new KindRegistry().Resolve("general", null).TextRubric!],
            rubric => Assert.Contains("\"to be confirmed\"", rubric));
    }

    [Theory]
    [InlineData("motion", "\"bySec\": 6.5")]
    [InlineData("motion", "#intro-stage { width: 1920px; height: 1080px;")]
    [InlineData("motion", "HTML, a <div> included, never goes inside ThreeCanvas")]
    [InlineData("document", "#set text(lang: \"pt\"")]
    [InlineData("document", "#context counter(page)")]
    [InlineData("document", "never \"* \"")]
    public void The_workers_are_told_what_real_jobs_got_wrong(string kind, string rule) =>
        Assert.Contains(rule, new KindRegistry().Resolve(kind, null).WorkerRules);

    [Fact]
    public void The_kind_rules_come_after_the_request_and_before_the_previous_error()
    {
        var prompt = LeadPrompt.JobPart(Lead with { KindRules = Motion.LeadRules });

        var request = prompt.IndexOf(Lead.Prompt, StringComparison.Ordinal);
        var rules = prompt.IndexOf("Plan it contract first", StringComparison.Ordinal);
        var error = prompt.IndexOf(Lead.PreviousError!, StringComparison.Ordinal);
        Assert.True(request < rules && rules < error);
        Assert.Contains(MotionTemplates.Design, prompt);
        Assert.Contains(MotionTemplates.Timeline, prompt);
        Assert.Contains(MotionTemplates.SceneAssertions, prompt);
    }
}
