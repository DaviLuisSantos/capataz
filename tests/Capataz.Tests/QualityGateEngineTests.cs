using Capataz.Core;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class QualityGateEngineTests
{
    private static readonly Subtask Work = new("work", "Implement feature", "Implement the requested behavior", ["src/a.cs"], [],
        "The behavior passes verification", "codex", Kind: SubtaskKinds.Implementation, Objective: "Ship feature",
        InScope: ["src/a.cs"], Verify: "dotnet test");
    private static readonly Subtask Review = Work with { Id = "review", Title = "Review feature", Kind = SubtaskKinds.Review, DependsOn = ["work"] };
    private static readonly TaskVerdictReport Revision = new(TaskVerdicts.NeedsRevision, "Correct validation", [new("error", "src/a.cs", 12, "Reject invalid input")]);
    private static QualityGateEngine Engine(int rounds = 3) => new(Options.Create(new CapatazOptions { Swarm = new() { MaxReviewRounds = rounds } }));

    [Fact]
    public void Revision_without_findings_is_refused()
    {
        var decision = Engine().Evaluate(new([Work, Review]), "review", Revision with { Findings = [] }, 0);
        Assert.False(decision.Accepted);
        Assert.Null(decision.Amendment);
    }

    [Fact]
    public void Revision_spawns_repair_then_review_without_waiting_on_failed_gate()
    {
        var successor = Work with { Id = "ship", DependsOn = ["review"], Files = [] };
        var plan = new Plan([Work, Review, successor]);
        var result = Engine().Evaluate(plan, "review", Revision, 0);
        Assert.True(result.Accepted);
        Assert.False(result.Passed);
        var amendment = Assert.IsType<PlanAmendment>(result.Amendment);
        var repair = amendment.Added.Single(task => task.Kind == SubtaskKinds.Repair);
        var review = amendment.Added.Single(task => task.Kind == SubtaskKinds.Review);
        Assert.Equal([repair.Id], review.DependsOn);
        Assert.DoesNotContain("review", repair.DependsOn);
        Assert.Contains("Reject invalid input", repair.Description);
        var updated = PlanAmender.Apply(plan, amendment);
        Assert.Equal([review.Id], updated.Subtasks.Single(task => task.Id == "ship").DependsOn);
        Assert.Equal(updated.Subtasks.Count, JobScheduler.PriorityOrder(updated).Count);
    }

    [Fact]
    public void Exhausted_rounds_escalate_without_a_manual_halt()
    {
        var result = Engine(2).Evaluate(new([Work, Review]), "review", Revision, 2);
        Assert.True(result.Accepted);
        Assert.True(result.Escalated);
        Assert.False(result.Passed);
        Assert.Null(result.Amendment);
        Assert.Equal(2, result.ReviewRound);
    }
}
