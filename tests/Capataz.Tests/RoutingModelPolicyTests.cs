using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>ModelPolicy with the unified selector: legacy untouched, shadow only records, active applies per action.</summary>
public sealed class RoutingModelPolicyTests
{
    private static readonly string[] All = ["dsh", "codex", "claude"];

    private readonly CapatazOptions _options = new();

    private static WorkerEntry Entry(string n) => WorkerDefaults.Resolve(n, new CapatazOptions());

    private static RouteSelectionResult Pick(string worker, string? model, string? effort)
    {
        var c = new RouteCandidate(worker, model, effort, Entry(worker), ModelFamilies.Of(Entry(worker), model));
        var ranked = new RouteScoreBreakdown(c, 1, 1, 1, 1, 0.2, 0, 0, 5, 0.9);
        return new RouteSelectionResult(true, c, "ok", [ranked], []);
    }

    private sealed class FakeSelector(Func<RouteSelectionRequest, RouteSelectionResult> pick) : IRouteSelector
    {
        public List<RouteSelectionRequest> Requests { get; } = [];

        public Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(pick(request));
        }
    }

    private sealed class FakeSink : IRouteShadowSink
    {
        public List<RouteShadowComparison> Items { get; } = [];

        public Task RecordAsync(RouteShadowComparison comparison, CancellationToken ct)
        {
            Items.Add(comparison);
            return Task.CompletedTask;
        }
    }

    private sealed class DenyBudget(string denied) : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(string.Equals(worker, denied, StringComparison.OrdinalIgnoreCase)
                ? new BudgetDecision(BudgetAction.Refuse, worker, "no money")
                : new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, "claude", null));

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-12", 0, null, 0, 0, 40, 0, 150, false, false));
    }

    private ModelPolicy Policy(IRouteSelector? selector, IRouteShadowSink? sink, IBudgetGuard? budget = null) =>
        Build.ModelPolicy(options: Options.Create(_options), budget: budget, selector: selector, shadowSink: sink);

    private static PolicyRequest Subtask(string worker = "dsh") =>
        new(CallRole.Subtask, "job", "A", 1, 0, worker, null, null, All, false, RouteReasons.Plan);

    private static PolicyRequest Route(string worker = "dsh") =>
        new(CallRole.Route, "", null, 1, 0, worker, null, null, All, false, RouteReasons.Router);

    private static PolicyRequest Repair(int attempt, string worker, string? model, string? effort, int rung = 1) =>
        new(CallRole.Repair, "job", "A", attempt, rung, worker, model, effort, All, false, RouteReasons.Repair);

    private static JobCreated Job(bool question = false, bool skipPlan = false) =>
        new("repo", "p", null, null, All, "HEAD", "c", PlanOnly: false, SkipPlan: skipPlan, Question: question);

    [Fact]
    public void The_worker_run_of_a_question_answers_and_of_a_job_without_plan_is_direct()
    {
        Assert.Equal(RouteAction.Answer, ModelPolicy.ActionOf(CallRole.Subtask, Job(question: true)));
        Assert.Equal(RouteAction.Direct, ModelPolicy.ActionOf(CallRole.Subtask, Job(skipPlan: true)));
        Assert.Equal(RouteAction.Subtask, ModelPolicy.ActionOf(CallRole.Subtask, Job()));
        Assert.Equal(RouteAction.Subtask, ModelPolicy.ActionOf(CallRole.Subtask, null));
        Assert.Equal(RouteAction.Triage, ModelPolicy.ActionOf(CallRole.Route, Job(question: true)));
    }

    [Fact]
    public async Task The_triage_is_recorded_under_the_job_it_routes()
    {
        var sink = new FakeSink();
        _options.Router.Multidimensional.Mode = RoutingModes.Shadow;

        await Policy(new FakeSelector(_ => Pick("codex", null, null)), sink)
            .ChooseAsync(Route() with { TraceJobId = "job-1" }, CancellationToken.None);

        var item = Assert.Single(sink.Items);
        Assert.Equal("Triage", item.Action);
        Assert.Equal("job-1", item.JobId);
    }

    [Fact]
    public async Task Active_plan_keeps_a_lead_the_catalog_does_not_run()
    {
        // gemini leads but is disabled as a worker: the selector only sees claude, and must not take the plan to it.
        var outside = Pick("claude", "sonnet", "medium") with { Excluded = [new WorkerExclusion("gemini", WorkerExclusions.Disabled)] };
        var sink = new FakeSink();
        _options.Router.Multidimensional.Mode = RoutingModes.Active;
        _options.Router.Multidimensional.ActiveActions = ["Plan"];
        var lead = new PolicyRequest(CallRole.Lead, "", null, 1, 0, "gemini", null, null, ["claude"], false, RouteReasons.Plan);

        var choice = await Policy(new FakeSelector(_ => outside), sink).ChooseAsync(lead, CancellationToken.None);

        Assert.Equal("gemini", choice.Route.Worker);
        Assert.False(Assert.Single(sink.Items).Applied);
    }

    [Fact]
    public async Task Active_plan_moves_to_the_reserve_lead_when_the_lead_circuit_is_open()
    {
        var open = Pick("claude", "sonnet", "medium") with { Excluded = [new WorkerExclusion("gemini", WorkerExclusions.CircuitOpen)] };
        _options.Router.Multidimensional.Mode = RoutingModes.Active;
        _options.Router.Multidimensional.ActiveActions = ["Plan"];
        var lead = new PolicyRequest(CallRole.Lead, "", null, 1, 0, "gemini", null, null, ["claude"], false, RouteReasons.Plan);

        var choice = await Policy(new FakeSelector(_ => open), new FakeSink()).ChooseAsync(lead, CancellationToken.None);

        Assert.Equal("claude", choice.Route.Worker);
    }

    [Fact]
    public async Task Legacy_mode_is_identical_and_never_calls_the_selector()
    {
        var selector = new FakeSelector(_ => throw new InvalidOperationException("must not be called"));
        var sink = new FakeSink();
        _options.Router.Multidimensional.Mode = RoutingModes.Legacy;

        var with = await Policy(selector, sink).ChooseAsync(Subtask(), CancellationToken.None);
        var without = await Policy(null, null).ChooseAsync(Subtask(), CancellationToken.None);

        Assert.Equal(without, with);
        Assert.Null(with.Route.Action);
        Assert.Empty(sink.Items);
        Assert.Empty(selector.Requests);
    }

    [Fact]
    public async Task Shadow_records_the_comparison_and_keeps_the_legacy_choice()
    {
        var selector = new FakeSelector(_ => Pick("codex", "gpt-6-luna", "high"));
        var sink = new FakeSink();
        _options.Router.Multidimensional.Mode = RoutingModes.Shadow;

        var choice = await Policy(selector, sink).ChooseAsync(Subtask(), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal("dsh", choice.Route.Worker);
        Assert.Equal("Subtask", choice.Route.Action);
        Assert.NotNull(choice.Route.Top);
        var item = Assert.Single(sink.Items);
        Assert.False(item.Applied);
        Assert.True(item.Diverged);
        Assert.Equal("codex", item.SelectedWorker);
        Assert.Equal("dsh", item.LegacyWorker);
    }

    [Fact]
    public async Task Shadow_survives_a_failing_selector()
    {
        var selector = new FakeSelector(_ => throw new InvalidOperationException("boom"));
        _options.Router.Multidimensional.Mode = RoutingModes.Shadow;

        var choice = await Policy(selector, new FakeSink()).ChooseAsync(Subtask(), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal("dsh", choice.Route.Worker);
    }

    [Fact]
    public async Task Active_applies_the_selection_only_for_the_active_actions()
    {
        var selector = new FakeSelector(_ => Pick("codex", "gpt-6-luna", "high"));
        var sink = new FakeSink();
        _options.Router.Multidimensional.Mode = RoutingModes.Active;
        _options.Router.Multidimensional.ActiveActions = ["Subtask"];
        var policy = Policy(selector, sink);

        var subtask = await policy.ChooseAsync(Subtask(), CancellationToken.None);
        var triage = await policy.ChooseAsync(Route(), CancellationToken.None);

        Assert.Equal(("codex", "gpt-6-luna", "high"), (subtask.Route.Worker, subtask.Route.Model, subtask.Route.Effort));
        Assert.Equal(RouteReasons.Router, subtask.Route.Reason);
        Assert.Equal("Subtask", subtask.Route.Action);
        Assert.Equal("dsh", triage.Route.Worker);
        Assert.Equal("Triage", triage.Route.Action);
        Assert.Equal([true, false], sink.Items.Select(i => i.Applied).ToArray());
    }

    [Fact]
    public async Task Active_keeps_the_legacy_choice_when_the_budget_refuses_the_selected_worker_or_nothing_is_found()
    {
        var sink = new FakeSink();
        _options.Router.Multidimensional.Mode = RoutingModes.Active;

        var refused = await Policy(new FakeSelector(_ => Pick("codex", null, null)), sink, new DenyBudget("codex"))
            .ChooseAsync(Subtask("dsh"), CancellationToken.None);
        Assert.True(refused.Proceed);
        Assert.Equal("dsh", refused.Route.Worker);
        Assert.False(Assert.Single(sink.Items).Applied);
        sink.Items.Clear();

        var none = new RouteSelectionResult(false, null, "none", [], [], RouteBlockReasons.NoAvailableWorker);
        var kept = await Policy(new FakeSelector(_ => none), sink).ChooseAsync(Subtask("dsh"), CancellationToken.None);
        Assert.True(kept.Proceed);
        Assert.Equal("dsh", kept.Route.Worker);
        Assert.False(Assert.Single(sink.Items).Applied);
    }

    [Fact]
    public async Task Repair_escalates_effort_then_changes_family()
    {
        _options.Repair.Rung1Attempts = 2;
        _options.Router.Multidimensional.Mode = RoutingModes.Active;
        var selector = new FakeSelector(r => r.Attempt == 1
            ? Pick("codex", "gpt-6-luna", "high")
            : Pick("dsh", "deepseek-v4-pro", null));
        var policy = Policy(selector, new FakeSink());

        var first = await policy.ChooseAsync(Repair(1, "codex", "gpt-6-luna", "low"), CancellationToken.None);
        var second = await policy.ChooseAsync(Repair(2, "codex", "gpt-6-luna", "high"), CancellationToken.None);

        Assert.Equal(("codex", "gpt-6-luna", "high"), (first.Route.Worker, first.Route.Model, first.Route.Effort));
        Assert.NotEqual(RouteReasons.CrossModelRepair, first.Route.Reason);
        Assert.Equal(("dsh", "deepseek-v4-pro"), (second.Route.Worker, second.Route.Model));
        Assert.Equal(RouteReasons.CrossModelRepair, second.Route.Reason);

        Assert.Equal(RouteAction.Repair, selector.Requests[1].Action);
        Assert.Equal(2, selector.Requests[1].Attempt);
        Assert.Equal("codex", selector.Requests[1].PreviousProvider);
        Assert.Equal("high", selector.Requests[1].PreviousEffort);
        Assert.Equal("openai", selector.Requests[1].AuthorModelFamily);
    }

    [Fact]
    public async Task Repair_rung_two_keeps_the_escalation_worker()
    {
        _options.Router.Multidimensional.Mode = RoutingModes.Active;
        var selector = new FakeSelector(_ => Pick("dsh", null, null));
        var sink = new FakeSink();

        var choice = await Policy(selector, sink).ChooseAsync(Repair(1, "claude", null, null, rung: 2), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal("claude", choice.Route.Worker);
        Assert.False(Assert.Single(sink.Items).Applied);
    }
}
