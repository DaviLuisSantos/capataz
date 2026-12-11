using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Stats;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class RuleAdvisorTests
{
    private static readonly CapatazOptions Options = new();

    private static IReadOnlyList<WorkerEntry> Workers(params string[] names) =>
        names.Select(n => WorkerDefaults.Resolve(n, Options)).ToList();

    private static AdvisorSuggestion Suggest(string prompt, RouteSignals? signals = null) =>
        RuleAdvisor.Suggest(new AdvisorInput(prompt, null, Workers("claude", "codex", "dsh"), signals ?? RouteSignals.Empty,
            PlanSkipSignals: true));

    [Theory]
    [InlineData("explain how the router works")]
    [InlineData("Verifique as pendências do projeto")]
    [InlineData("quais são os próximos passos?")]
    public void Read_verbs_suggest_an_answer(string prompt)
    {
        var suggestion = Suggest(prompt);

        Assert.Equal("answer", suggestion.Exit);
        Assert.Equal("answer.verbs+worker.cheapest", suggestion.Rule);
    }

    [Theory]
    [InlineData("o que tem no README?")]
    [InlineData("Como funciona o roteador?")]
    [InlineData("Por que o login falha?")]
    [InlineData("which worker runs the questions?")]
    public void A_question_without_a_change_suggests_an_answer(string prompt)
    {
        var suggestion = Suggest(prompt);

        Assert.Equal("answer", suggestion.Exit);
        Assert.Equal("answer.question+worker.cheapest", suggestion.Rule);
    }

    [Theory]
    [InlineData("tem como colocar um botao de sair?")]
    [InlineData("por que não usar cache aqui?")]
    [InlineData("como corrigir o login?")]
    [InlineData("o botao pode ficar azul?")]
    [InlineData("Como usuario, quero um botao de sair")]
    public void A_request_for_a_change_is_not_a_question(string prompt) =>
        Assert.NotEqual("answer", Suggest(prompt).Exit);

    [Theory]
    [InlineData("Implemente:\n- exportar em CSV\n- tema escuro na tela inicial")]
    [InlineData("resolve issues #12 and #15")]
    public void A_list_or_several_issues_suggest_a_plan(string prompt)
    {
        var suggestion = Suggest(prompt);

        Assert.Equal("plan", suggestion.Exit);
        Assert.Equal("plan.list+worker.cheapest", suggestion.Rule);
    }

    [Fact]
    public void A_short_single_change_goes_direct()
    {
        var suggestion = Suggest("fix the typo in README.md");

        Assert.Equal("direct", suggestion.Exit);
        Assert.Equal("direct.single+worker.cheapest", suggestion.Rule);
    }

    [Theory]
    [InlineData("rename the Foo class everywhere")]
    [InlineData("resolve #12:\n- add the field\n- show it on the page")]
    public void Anything_else_goes_direct_by_default(string prompt)
    {
        var suggestion = Suggest(prompt);

        Assert.Equal("direct", suggestion.Exit);
        Assert.Equal("direct.default+worker.cheapest", suggestion.Rule);
    }

    [Fact]
    public void The_cheapest_worker_is_suggested()
    {
        var suggestion = Suggest("fix the typo");

        Assert.Equal("dsh", suggestion.Worker);
        Assert.EndsWith("+worker.cheapest", suggestion.Rule);
        Assert.Null(suggestion.Effort);
    }

    private static HistorySignal Past(bool question, bool thisRepo, int runs, int succeeded)
    {
        var (low, high) = ArmStatistics.Wilson(succeeded, runs);
        return new HistorySignal("dsh", question, thisRepo, runs, succeeded, 1000, low, high);
    }

    [Fact]
    public void Bad_history_of_the_same_kind_in_this_repository_changes_the_worker()
    {
        var suggestion = Suggest("fix the typo",
            new RouteSignals([], [Past(question: false, thisRepo: true, runs: 10, succeeded: 1)]));

        Assert.Equal("codex", suggestion.Worker);
        Assert.EndsWith("+worker.history", suggestion.Rule);
    }

    [Theory]
    [InlineData(false, true, 2, 0)] // too few runs
    [InlineData(false, true, 4, 2)] // half succeeded
    [InlineData(false, true, 3, 1)] // one in three is not enough evidence
    [InlineData(false, true, 3, 0)] // nor three failures
    [InlineData(false, false, 5, 0)] // other repositories
    [InlineData(true, true, 5, 0)] // other kind
    public void Other_history_keeps_the_cheapest(bool question, bool thisRepo, int runs, int succeeded)
    {
        var suggestion = Suggest("fix the typo",
            new RouteSignals([], [Past(question, thisRepo, runs, succeeded)]));

        Assert.Equal("dsh", suggestion.Worker);
    }

    [Fact]
    public void A_worker_near_its_quota_is_avoided()
    {
        var options = new CapatazOptions();
        options.Workers["codex"] = new WorkerEntryOptions { CostRank = 1 };
        var workers = new[] { WorkerDefaults.Resolve("codex", options), WorkerDefaults.Resolve("dsh", options) };
        var signals = new RouteSignals([new QuotaSignal("codex", 75, "week", null)], []);

        var suggestion = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, signals, PlanSkipSignals: true));

        Assert.Equal("dsh", suggestion.Worker);
        Assert.EndsWith("+worker.quota", suggestion.Rule);
    }

    [Fact]
    public void A_worker_that_needs_a_plan_loses_to_codex_unless_signals_skip_the_plan()
    {
        var workers = Workers("codex", "dsh");

        var withPlan = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, RouteSignals.Empty));
        var skipped = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, RouteSignals.Empty, PlanSkipSignals: true));

        Assert.Equal("codex", withPlan.Worker);
        Assert.Equal("dsh", skipped.Worker);
    }

    [Fact]
    public void The_dsh_peak_does_not_affect_other_paid_workers()
    {
        var workers = Workers("gemini", "copilot", "dsh");
        var peak = new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);

        var suggestion = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, RouteSignals.Empty,
            At: peak, Price: new ModelPrice(), PlanSkipSignals: true));

        Assert.Equal("gemini", suggestion.Worker);
    }

    [Fact]
    public void Peak_hours_prefer_the_subscription_worker_over_the_paid_one()
    {
        var workers = Workers("codex", "dsh");
        var price = new ModelPrice();
        var off = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var peak = new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);

        var offPeak = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, RouteSignals.Empty, At: off, Price: price,
            PlanSkipSignals: true));
        var atPeak = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, RouteSignals.Empty, At: peak, Price: price,
            PlanSkipSignals: true));

        Assert.Equal("dsh", offPeak.Worker);
        Assert.Equal("codex", atPeak.Worker);
    }

    [Fact]
    public void A_direct_worker_is_never_suggested()
    {
        var suggestion = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, Workers("claude"), RouteSignals.Empty));

        Assert.Equal("", suggestion.Worker);
        Assert.Equal("direct.single", suggestion.Rule);
    }

    [Fact]
    public void The_same_input_gives_the_same_suggestion()
    {
        var input = new AdvisorInput("Corrija o erro no login", null, Workers("claude", "codex", "dsh"), RouteSignals.Empty);

        Assert.Equal(RuleAdvisor.Suggest(input), RuleAdvisor.Suggest(input));
    }

    [Fact]
    public void Prefers_previous_worker_affinity_and_marks_high_confidence_on_unambiguous_prompts()
    {
        var list = Workers("claude", "codex", "dsh");
        var affinityInput = new AdvisorInput("Corrija Slug.cs", null, list, RouteSignals.Empty, PreviousWorker: "codex");
        var affinity = RuleAdvisor.Suggest(affinityInput);
        var question = RuleAdvisor.Suggest(new AdvisorInput("Quais sao os proximos passos?", null, list, RouteSignals.Empty));

        Assert.Equal("codex", affinity.Worker);
        Assert.Contains(RuleAdvisor.WorkerAffinity, affinity.Rule);
        Assert.Equal("high", affinity.Confidence);
        Assert.Equal("answer", question.Exit);
        Assert.Equal("high", question.Confidence);
    }
}
