using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

/// <summary>Free workers beat paid ones; within the same billing tier, simple tasks go to SimpleOnly and hard tasks to stronger ones.</summary>
public class SimpleWorkerRoutingTests
{
    private static readonly CapatazOptions Options = new() { OpenCode = { Enabled = true } };
    private static readonly CapatazOptions FreeTierOptions = new() { OpenCode = { Enabled = true }, Gemini = { FreeTierOnly = true } };

    private static IReadOnlyList<WorkerEntry> Workers(params string[] names) =>
        names.Select(n => WorkerDefaults.Resolve(n, Options)).ToList();

    private static IReadOnlyList<WorkerEntry> FreeWorkers(params string[] names) =>
        names.Select(n => WorkerDefaults.Resolve(n, FreeTierOptions)).ToList();

    private static string Pick(string prompt, string? previous = null, string? conversation = null, RouteSignals? signals = null) =>
        RuleAdvisor.Suggest(new AdvisorInput(prompt, conversation, Workers("gemini", "opencode"), signals ?? RouteSignals.Empty, previous)).Worker;

    private static string PickWithinFree(string prompt, string? previous = null, string? conversation = null, RouteSignals? signals = null) =>
        RuleAdvisor.Suggest(new AdvisorInput(prompt, conversation, FreeWorkers("gemini", "opencode"), signals ?? RouteSignals.Empty, previous)).Worker;

    [Theory]
    [InlineData("fix the typo in README.md")]
    [InlineData("Troque a cor do botão de salvar para azul")]
    [InlineData("onde fica a configuração da porta?")]
    public void A_simple_task_goes_to_the_free_worker(string prompt) => Assert.Equal("opencode", Pick(prompt));

    [Theory]
    [InlineData("Pesquise como os grandes players mostram o log da IA e melhore o nosso")]
    [InlineData("Analise e monte um plano de resolução pra issue 49")]
    [InlineData("corrija o deadlock do agendador")]
    [InlineData("resolve #12")]
    [InlineData("refatore o roteador")]
    [InlineData("adicione a biblioteca Polly ao projeto")]
    [InlineData("Implemente:\n- exportar em CSV\n- tema escuro na tela inicial")]
    public void A_harder_task_prefers_free_over_paid_and_stronger_within_same_tier(string prompt)
    {
        Assert.Equal("opencode", Pick(prompt));
        Assert.Equal("gemini", PickWithinFree(prompt));
    }

    [Fact]
    public void Thread_affinity_does_not_hold_a_simple_task_on_the_paid_worker() =>
        Assert.Equal("opencode", Pick("fix the typo in README.md", previous: "gemini", conversation: "before"));

    [Fact]
    public void Thread_affinity_does_not_hold_a_hard_task_on_the_simple_only_worker_in_same_tier() =>
        Assert.Equal("gemini", PickWithinFree("corrija o deadlock do agendador", previous: "opencode", conversation: "before"));

    [Fact]
    public void A_follow_up_that_only_points_at_the_conversation_is_not_simple()
    {
        Assert.Equal("gemini", PickWithinFree("pode fazer isso", previous: "gemini", conversation: "a long design"));
        Assert.Equal("gemini", PickWithinFree("Execute", previous: "gemini", conversation: "a long design"));
    }

    [Fact]
    public void A_free_worker_near_its_quota_leaves_the_simple_task_to_the_next()
    {
        var signals = new RouteSignals([new QuotaSignal("opencode", 95, "day", null)], []);

        Assert.Equal("gemini", Pick("fix the typo in README.md", signals: signals));
    }

    [Fact]
    public void The_free_worker_still_takes_a_hard_task_when_alone() =>
        Assert.Equal("opencode", RuleAdvisor.Suggest(
            new AdvisorInput("corrija o deadlock", null, Workers("opencode"), RouteSignals.Empty)).Worker);

    [Fact]
    public void The_flag_can_be_turned_off()
    {
        var options = new CapatazOptions { OpenCode = { Enabled = true } };
        options.Workers["opencode"] = new WorkerEntryOptions { SimpleOnly = false };

        Assert.True(WorkerDefaults.Resolve("opencode", Options).SimpleOnly);
        Assert.False(WorkerDefaults.Resolve("opencode", options).SimpleOnly);
    }

    [Fact]
    public void The_rules_router_follows_the_same_split()
    {
        Assert.Equal("opencode", RuleRouter.Decide(FreeWorkers("gemini", "opencode"), "r", "fix the typo in README.md").Worker);
        Assert.Equal("gemini", RuleRouter.Decide(FreeWorkers("gemini", "opencode"), "r", "corrija o deadlock do agendador").Worker);
    }

    [Fact]
    public void The_lead_is_told_which_workers_are_for_simple_subtasks()
    {
        var request = new LeadRequest("repo", "job", ["opencode", "gemini"], null, null);

        Assert.Contains("Use opencode only for simple subtasks", LeadPrompt.JobPart(request with { SimpleWorkers = ["opencode"] }));
        Assert.DoesNotContain("only for simple subtasks", LeadPrompt.JobPart(request));
        // Nobody else to give the harder ones to.
        Assert.DoesNotContain("only for simple subtasks",
            LeadPrompt.JobPart(request with { AllowedWorkers = ["opencode"], SimpleWorkers = ["opencode"] }));
    }

    [Fact]
    public void Keys_saved_after_the_parent_process_started_are_imported()
    {
        var process = new Dictionary<string, string?> { ["SET"] = "own" };
        var user = new Dictionary<string, string?> { ["SET"] = "user", ["NEW"] = "key", ["BLANK"] = " " };

        var imported = UserEnvironment.Import(["SET", "NEW", "BLANK", "MISSING"],
            process.GetValueOrDefault, user.GetValueOrDefault, (name, value) => process[name] = value);

        Assert.Equal(["NEW"], imported);
        Assert.Equal("own", process["SET"]);
        Assert.Equal("key", process["NEW"]);
        Assert.False(process.ContainsKey("BLANK"));
    }
}
