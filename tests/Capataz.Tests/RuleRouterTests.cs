using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class RuleRouterTests
{
    private static readonly CapatazOptions Options = new();

    private static IReadOnlyList<WorkerEntry> Workers(params string[] names) =>
        names.Select(n => WorkerDefaults.Resolve(n, Options)).ToList();

    [Fact]
    public void A_request_to_change_something_is_not_a_question()
    {
        var decision = RuleRouter.Decide(Workers("codex", "claude"), "r", "altere X para Y");

        Assert.False(decision.Question);
        Assert.Equal("direct", decision.Exit);
        Assert.Equal("codex", decision.Worker);
    }

    [Fact]
    public void A_pure_question_is_answered()
    {
        var decision = RuleRouter.Decide(Workers("codex", "claude"), "r", "Quais sao os proximos passos?");

        Assert.True(decision.Question);
        Assert.Equal("answer", decision.Exit);
    }

    [Fact]
    public void A_list_of_issues_becomes_a_plan()
    {
        var decision = RuleRouter.Decide(Workers("codex"), "r", "Resolva #1 e #2");

        Assert.False(decision.Question);
        Assert.True(decision.Plan);
        Assert.Equal("plan", decision.Exit);
    }

    [Fact]
    public void Without_a_prompt_the_decision_stays_a_question()
    {
        var decision = RuleRouter.Decide(Workers("codex"), "r");

        Assert.True(decision.Question);
        Assert.False(decision.Plan);
    }

    [Fact]
    public void The_direct_worker_is_only_picked_when_alone_and_never_gets_a_plan()
    {
        Assert.Equal("codex", RuleRouter.Decide(Workers("claude", "codex"), "r", "altere X").Worker);

        var alone = RuleRouter.Decide(Workers("claude"), "r", "Resolva #1 e #2");

        Assert.Equal("claude", alone.Worker);
        Assert.False(alone.Plan);
    }

    [Fact]
    public void A_worker_that_needs_a_plan_loses_to_codex()
    {
        Assert.Equal("codex", RuleRouter.Decide(Workers("dsh", "codex"), "r", "altere X").Worker);
    }
}
