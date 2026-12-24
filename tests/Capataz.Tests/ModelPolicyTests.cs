using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Routing;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Every call role and every reason of <see cref="ModelPolicy"/>, on a real store and a scripted budget.</summary>
public class ModelPolicyTests : IAsyncLifetime
{
    private static readonly string[] All = ["dsh", "codex", "claude"];

    private readonly TempDir _data = new("capataz-policy");
    private readonly CapatazOptions _options = new();
    private readonly ScriptedBudget _budget = new();
    private SqliteEventStore _store = null!;

    public async Task InitializeAsync()
    {
        var paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
    }

    public Task DisposeAsync()
    {
        _data.Dispose();
        return Task.CompletedTask;
    }

    private ModelPolicy Policy() => Build.ModelPolicy(_store, Options.Create(_options), _budget);

    private Task<PolicyChoice> ChooseAsync(PolicyRequest request) => Policy().ChooseAsync(request, CancellationToken.None);

    private static PolicyRequest Route(string worker, string? model = null, string? effort = null, bool force = false,
        string[]? allowed = null) =>
        new(CallRole.Route, "", null, 1, 0, worker, model, effort, allowed ?? All, force, RouteReasons.Router);

    private static PolicyRequest Lead(string lead, int attempt = 1, string? reserve = null) =>
        new(CallRole.Lead, "job", null, attempt, 0, lead, null, null, reserve is null ? [] : [reserve], false, RouteReasons.Plan);

    private static PolicyRequest SubtaskCall(string worker, string jobId = "job") =>
        new(CallRole.Subtask, jobId, "A", 1, 0, worker, null, null, All, false, RouteReasons.Plan);

    private static PolicyRequest Repair(int rung, string worker, int attempt = 1, string jobId = "job") =>
        new(CallRole.Repair, jobId, "A", attempt, rung, worker, null, null, All, false, RouteReasons.Repair);

    private Task CreateJobAsync(string jobId, RouteDecision decision) => _store.AppendAsync(
        jobId, JobEventTypes.JobCreated,
        new JobCreated("repo", "Do it", null, null, All, "HEAD", "abc", false, Decision: decision),
        new EventScope(jobId, null));

    private Task LogRepairAsync(string jobId, int rung) => _store.AppendAsync(
        jobId, JobEventTypes.RepairStarted, new RepairStarted("subtask:A", rung, 1, "claude", "build_failed"),
        new EventScope(jobId, "A"));

    [Theory]
    [InlineData(0, false, "claude", "opus", RouteReasons.Router)]
    [InlineData(1, false, "codex", null, RouteReasons.BudgetSwap)] // the routing call takes the last one
    [InlineData(1, true, "claude", "opus", RouteReasons.Router)]
    public async Task Route_replaces_claude_when_no_call_is_left_for_it(
        int used, bool force, string worker, string? model, string reason)
    {
        _budget.Status = (used, 2);

        var choice = await ChooseAsync(Route("claude", "opus", "high", force));

        Assert.True(choice.Proceed);
        Assert.Equal((worker, model, "high", reason),
            (choice.Route.Worker, choice.Route.Model, choice.Route.Effort, choice.Route.Reason));
        Assert.Equal("route", choice.Route.Role);
        Assert.Equal(reason == RouteReasons.BudgetSwap, choice.Route.Diverged);
    }

    [Fact]
    public async Task Route_keeps_a_cheap_worker_and_a_claude_without_alternative()
    {
        _budget.Status = (2, 2);

        var cheap = await ChooseAsync(Route("dsh"));
        var alone = await ChooseAsync(Route("claude", allowed: ["claude"]));

        Assert.Equal(("dsh", RouteReasons.Router), (cheap.Route.Worker, cheap.Route.Reason));
        Assert.Equal(("claude", RouteReasons.Router), (alone.Route.Worker, alone.Route.Reason));
    }

    [Theory]
    [InlineData("claude", 1, "sonnet", RouteReasons.Plan)]
    [InlineData("claude", 2, "opus", RouteReasons.EscalationModel)]
    [InlineData("codex", 2, null, RouteReasons.Plan)] // Codex never gets a Claude model name
    public async Task Lead_picks_the_model_of_the_attempt(string lead, int attempt, string? model, string reason)
    {
        _options.Lead.Model = "sonnet";
        _options.Lead.EscalationModel = "opus";

        var choice = await ChooseAsync(Lead(lead, attempt));

        Assert.True(choice.Proceed);
        Assert.Equal((lead, model, reason), (choice.Route.Worker, choice.Route.Model, choice.Route.Reason));
    }

    [Fact]
    public async Task Lead_retry_keeps_the_model_without_an_escalation_model()
    {
        _options.Lead.Model = "haiku";
        _options.Lead.EscalationModel = null;

        var choice = await ChooseAsync(Lead("claude", 2));

        Assert.Equal(("haiku", RouteReasons.Plan), (choice.Route.Model, choice.Route.Reason));
    }

    [Fact]
    public async Task A_refused_lead_uses_the_reserve_or_stops()
    {
        _budget.RefuseClaude = true;

        var reserve = await ChooseAsync(Lead("claude", reserve: "codex"));
        var none = await ChooseAsync(Lead("claude"));

        Assert.True(reserve.Proceed);
        Assert.Equal(("codex", null, RouteReasons.LeadFallback),
            (reserve.Route.Worker, reserve.Route.Model, reserve.Route.Reason));
        Assert.False(none.Proceed);
        Assert.Equal("no calls left", none.StopReason);
    }

    [Fact]
    public async Task A_codex_lead_is_not_gated_by_the_claude_budget()
    {
        _budget.RefuseClaude = true;

        var choice = await ChooseAsync(Lead("codex", reserve: "claude"));

        Assert.True(choice.Proceed);
        Assert.Equal("codex", choice.Route.Worker);
        Assert.Equal(0, _budget.ClaudeChecks);
    }

    [Theory]
    [InlineData("codex", "high")]
    [InlineData("dsh", null)]
    public async Task Subtask_takes_the_decision_settings_only_for_its_worker(string worker, string? effort)
    {
        await CreateJobAsync("job", new RouteDecision(false, "codex", null, "high", true, "r", "haiku"));

        var choice = await ChooseAsync(SubtaskCall(worker));

        Assert.True(choice.Proceed);
        Assert.Equal((worker, effort, RouteReasons.Plan), (choice.Route.Worker, choice.Route.Effort, choice.Route.Reason));
        Assert.False(choice.Route.Diverged);
    }

    [Theory]
    [InlineData(true, "haiku", "high")]
    [InlineData(false, "sonnet", "low")] // chosen by the router: the selector is free to change it
    public async Task The_active_selector_keeps_the_model_and_effort_the_request_named(bool pinned, string model, string effort)
    {
        _options.Router.Multidimensional.Mode = RoutingModes.Active;
        var options = Options.Create(_options);
        var catalog = new DefaultCatalog();
        var policy = Build.ModelPolicy(_store, options, _budget, catalog,
            selector: Build.UnifiedRouteSelector(catalog, options));
        await CreateJobAsync("job", new RouteDecision(false, "claude", "haiku", "high", false, "r", "rules",
            AutoWorkers: false, ModelPinned: pinned, EffortPinned: pinned));

        var choice = await policy.ChooseAsync(SubtaskCall("claude") with { AllowedWorkers = ["claude"] }, CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("claude", model, effort), (choice.Route.Worker, choice.Route.Model, choice.Route.Effort));
    }

    private sealed class DefaultCatalog : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All { get; } = [.. ModelPolicyTests.All.Select(n => WorkerDefaults.Resolve(n, new CapatazOptions()))];

        public WorkerEntry Get(string name) => WorkerDefaults.Resolve(name, new CapatazOptions());

        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct,
            int? promptTokens = null) => Task.FromResult(new Eligibility([.. candidates.Select(Get)], []));
    }

    [Fact]
    public async Task The_decision_is_found_after_a_job_accepted_event()
    {
        await _store.AppendAsync("job", JobEventTypes.JobAccepted,
            new JobAccepted(new CreateJobRequest("repo", "Do it", null, null, null, null, null)), new EventScope("job", null));
        await CreateJobAsync("job", new RouteDecision(false, "codex", null, "high", true, "r", "haiku"));

        var first = await ChooseAsync(SubtaskCall("codex"));
        var second = await ChooseAsync(SubtaskCall("codex"));

        Assert.Equal("high", first.Route.Effort);
        Assert.Equal("high", second.Route.Effort);
    }

    [Fact]
    public async Task Subtask_swapped_by_the_budget_gets_the_settings_of_the_new_worker()
    {
        await CreateJobAsync("job", new RouteDecision(false, "codex", null, "high", true, "r", "haiku"));
        _budget.Worker = new BudgetDecision(BudgetAction.Swap, "codex", "money");

        var choice = await ChooseAsync(SubtaskCall("dsh"));

        Assert.Equal(("codex", "high", RouteReasons.BudgetSwap),
            (choice.Route.Worker, choice.Route.Effort, choice.Route.Reason));
        Assert.Equal("dsh", choice.Route.PlannedWorker);
        Assert.True(choice.Route.Diverged);
    }

    [Fact]
    public async Task Subtask_refused_by_the_budget_stops()
    {
        _budget.Worker = new BudgetDecision(BudgetAction.Refuse, "dsh", "money limit");

        var choice = await ChooseAsync(SubtaskCall("dsh"));

        Assert.False(choice.Proceed);
        Assert.Equal("money limit", choice.StopReason);
    }

    [Fact]
    public async Task Rung_1_uses_the_configured_worker_on_the_first_attempt_only()
    {
        _options.Repair.Rung1Worker = "codex";
        _options.Repair.Rung1Attempts = 2;

        var first = await ChooseAsync(Repair(1, "dsh"));
        var second = await ChooseAsync(Repair(1, "dsh", attempt: 2));
        var third = await ChooseAsync(Repair(1, "dsh", attempt: 3));

        Assert.Equal(("codex", RouteReasons.Repair), (first.Route.Worker, first.Route.Reason));
        Assert.Equal("dsh", second.Route.Worker); // the worker of the attempt before, as the caller passes it
        Assert.False(third.Proceed);
        Assert.Null(third.StopReason);
    }

    [Fact]
    public async Task Rung_1_follows_the_budget_and_never_runs_claude()
    {
        _budget.Worker = new BudgetDecision(BudgetAction.Swap, "codex", "money");
        var swapped = await ChooseAsync(Repair(1, "dsh"));
        _budget.Worker = new BudgetDecision(BudgetAction.Swap, "claude", "money");
        var toClaude = await ChooseAsync(Repair(1, "dsh"));
        _budget.Worker = new BudgetDecision(BudgetAction.Refuse, "dsh", "money limit");
        var refused = await ChooseAsync(Repair(1, "dsh"));
        _budget.Worker = null;
        var claude = await ChooseAsync(Repair(1, "claude"));

        Assert.Equal(("codex", RouteReasons.BudgetSwap), (swapped.Route.Worker, swapped.Route.Reason));
        Assert.False(toClaude.Proceed);
        Assert.False(refused.Proceed);
        Assert.Equal("money limit", refused.StopReason);
        Assert.False(claude.Proceed);
    }

    [Fact]
    public async Task Rung_2_stops_at_its_attempts_and_at_the_claude_budget()
    {
        _options.Repair.Rung2Attempts = 1;
        var allowed = await ChooseAsync(Repair(2, "claude"));
        var beyond = await ChooseAsync(Repair(2, "claude", attempt: 2));
        _budget.RefuseClaude = true;
        var refused = await ChooseAsync(Repair(2, "claude"));

        Assert.True(allowed.Proceed);
        Assert.Equal(("claude", RouteReasons.Repair), (allowed.Route.Worker, allowed.Route.Reason));
        Assert.False(beyond.Proceed);
        Assert.Null(beyond.StopReason);
        Assert.False(refused.Proceed);
        Assert.Equal("no calls left", refused.StopReason);
    }

    [Theory]
    [InlineData("swarm", "codex", false)] // the rescue would count as the arm's own success
    [InlineData("claude", "claude", true)]
    [InlineData("golden", "codex", true)] // the golden set measures the configuration as it is
    public async Task A_paired_arm_is_repaired_only_by_its_own_workers(string arm, string worker, bool proceeds)
    {
        await _store.AppendAsync("job", JobEventTypes.JobCreated,
            new JobCreated("repo", "Do it", null, null, [worker], "HEAD", "abc", false, Paired: new("set", "t1", arm)),
            new EventScope("job", null));

        var choice = await ChooseAsync(Repair(2, "claude") with { AllowedWorkers = [worker] });

        Assert.Equal(proceeds, choice.Proceed);
    }

    [Fact]
    public async Task Parallel_repairs_never_exceed_the_claude_call_limit_of_a_job()
    {
        _options.Repair.MaxClaudeCalls = 2;
        var policy = Policy();

        var choices = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => policy.ChooseAsync(Repair(2, "claude"), CancellationToken.None))));
        var other = await policy.ChooseAsync(Repair(2, "claude", jobId: "other"), CancellationToken.None);

        Assert.Equal(2, choices.Count(c => c.Proceed));
        Assert.All(choices.Where(c => !c.Proceed), c => Assert.NotNull(c.StopReason));
        Assert.True(other.Proceed);
    }

    [Fact]
    public async Task The_claude_call_limit_counts_the_log_without_counting_a_reservation_twice()
    {
        _options.Repair.MaxClaudeCalls = 3;
        await LogRepairAsync("job", 1); // the cheap rung does not count
        await LogRepairAsync("job", 2); // written before this policy existed
        var policy = Policy();

        var second = await policy.ChooseAsync(Repair(2, "claude"), CancellationToken.None);
        await LogRepairAsync("job", 2);
        var third = await policy.ChooseAsync(Repair(2, "claude"), CancellationToken.None);
        var fourth = await policy.ChooseAsync(Repair(2, "claude"), CancellationToken.None);

        Assert.True(second.Proceed);
        Assert.True(third.Proceed);
        Assert.False(fourth.Proceed);
    }

    [Fact]
    public async Task Rung_1_falls_back_to_cross_model_cheap_worker_when_catalog_is_present()
    {
        _options.Repair.Rung1Attempts = 1;
        _options.Repair.CrossModelRung1 = true;
        var registry = new Capataz.Core.Workers.WorkerRegistry(
            All.Select(n => (Capataz.Core.Workers.IWorker)new FakeWorker(new FakeWorkerOptions { Name = n })));
        var catalog = Build.WorkerCatalog(registry, Options.Create(_options));
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, catalog);

        var first = await policy.ChooseAsync(Repair(1, "dsh", attempt: 1), CancellationToken.None);
        var cross = await policy.ChooseAsync(Repair(1, "dsh", attempt: 2) with { ExcludedWorkers = ["dsh"] }, CancellationToken.None);
        var third = await policy.ChooseAsync(Repair(1, "dsh", attempt: 3) with { ExcludedWorkers = ["dsh", "codex"] }, CancellationToken.None);

        Assert.True(first.Proceed);
        Assert.Equal("dsh", first.Route.Worker);
        Assert.True(cross.Proceed);
        Assert.Equal("codex", cross.Route.Worker);
        Assert.Equal(RouteReasons.CrossModelRepair, cross.Route.Reason);
        Assert.False(third.Proceed);
    }

    /// <summary>A policy over a catalog of these registered workers.</summary>
    private ModelPolicy CatalogPolicy(params string[] names)
    {
        var registry = new WorkerRegistry(names.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n })));
        return Build.ModelPolicy(_store, Options.Create(_options), _budget, Build.WorkerCatalog(registry, Options.Create(_options)));
    }

    /// <summary>A second DeepSeek worker, cheaper than `codex`.</summary>
    private void AddSameFamilyAsDsh() => _options.Workers["twin"] =
        new WorkerEntryOptions { ModelFamily = "deepseek", CostRank = 15, CheapRepair = true };

    [Theory]
    [InlineData(true, "codex")] // another family wins over a cheaper worker of the same one
    [InlineData(false, "twin")] // without another family, the cheapest as before
    public async Task Cross_model_repair_prefers_another_model_family(bool withCodex, string expected)
    {
        _options.Repair.Rung1Attempts = 1;
        AddSameFamilyAsDsh();
        string[] names = withCodex ? ["dsh", "twin", "codex"] : ["dsh", "twin"];

        var choice = await CatalogPolicy(names).ChooseAsync(
            Repair(1, "dsh", attempt: 2) with { AllowedWorkers = names, ExcludedWorkers = ["dsh"] }, CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal((expected, RouteReasons.CrossModelRepair), (choice.Route.Worker, choice.Route.Reason));
    }

    [Theory]
    [InlineData(RepairKind.SubtaskNoChanges, true, "codex", RouteReasons.CrossModelRepair)]
    [InlineData(RepairKind.SubtaskMaxSteps, true, "codex", RouteReasons.CrossModelRepair)]
    [InlineData(RepairKind.IntegrationTest, true, "codex", RouteReasons.CrossModelRepair)]
    [InlineData(RepairKind.SubtaskBuild, true, "dsh", RouteReasons.Repair)]
    [InlineData(RepairKind.SubtaskNoChanges, false, "dsh", RouteReasons.Repair)]
    public async Task First_repair_attempt_goes_cross_family_for_some_kinds(
        RepairKind kind, bool crossModel, string worker, string reason)
    {
        _options.Repair.CrossModelRung1 = crossModel;
        AddSameFamilyAsDsh();

        var choice = await CatalogPolicy("dsh", "twin", "codex").ChooseAsync(
            Repair(1, "dsh") with { Kind = kind, AllowedWorkers = ["dsh", "twin", "codex"] }, CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal((worker, reason), (choice.Route.Worker, choice.Route.Reason));
    }

    [Theory]
    [InlineData(true, "codex")] // neither author
    [InlineData(false, "dsh")] // nobody else: one of them
    public async Task A_conflict_is_repaired_by_who_wrote_neither_side(bool another, string expected)
    {
        AddSameFamilyAsDsh();
        string[] names = another ? ["dsh", "twin", "codex"] : ["dsh", "twin"];

        var choice = await CatalogPolicy(names).ChooseAsync(
            Repair(1, "dsh") with { Kind = RepairKind.IntegrationConflict, AllowedWorkers = names, ExcludedWorkers = ["twin", "dsh"] },
            CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(expected, choice.Route.Worker);
    }

    [Fact]
    public async Task First_repair_attempt_takes_another_worker_of_the_same_family_and_keeps_the_worker_without_any()
    {
        AddSameFamilyAsDsh();
        var request = Repair(1, "dsh") with { Kind = RepairKind.SubtaskNoChanges, AllowedWorkers = ["dsh", "twin"] };

        var other = await CatalogPolicy("dsh", "twin").ChooseAsync(request, CancellationToken.None);
        var alone = await CatalogPolicy("dsh").ChooseAsync(request, CancellationToken.None);

        Assert.True(other.Proceed);
        Assert.Equal(("twin", RouteReasons.CrossModelRepair), (other.Route.Worker, other.Route.Reason));
        Assert.True(alone.Proceed);
        Assert.Equal(("dsh", RouteReasons.Repair), (alone.Route.Worker, alone.Route.Reason));
    }

    [Theory]
    [InlineData(RepairKind.SubtaskNoChanges, true, true)]
    [InlineData(RepairKind.SubtaskMaxSteps, true, true)]
    [InlineData(RepairKind.SubtaskBuild, true, false)]
    [InlineData(RepairKind.SubtaskNoChanges, false, false)]
    public async Task First_repair_attempt_after_claude_goes_to_a_cheap_worker_for_some_kinds(
        RepairKind kind, bool crossModel, bool proceeds)
    {
        _options.Repair.CrossModelRung1 = crossModel;

        var choice = await CatalogPolicy(All).ChooseAsync(Repair(1, "claude") with { Kind = kind }, CancellationToken.None);

        Assert.Equal(proceeds, choice.Proceed);
        if (proceeds)
            Assert.Equal(("dsh", RouteReasons.CrossModelRepair), (choice.Route.Worker, choice.Route.Reason));
    }

    [Fact]
    public async Task First_repair_attempt_leaves_the_worker_whose_model_is_of_another_family_than_its_own()
    {
        var choice = await CatalogPolicy("dsh", "codex").ChooseAsync(
            Repair(1, "dsh") with { Kind = RepairKind.SubtaskMaxSteps, PlannedModel = "qwen-coder", AllowedWorkers = ["dsh", "codex"] },
            CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("codex", RouteReasons.CrossModelRepair), (choice.Route.Worker, choice.Route.Reason));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task An_unavailable_lead_hands_the_attempt_to_the_reserve_instead_of_escalating(int attempt)
    {
        _options.Lead.Model = "sonnet";
        _options.Lead.EscalationModel = "opus";
        _options.Lead.EscalationProvider = "claude";
        var health = new ScriptedHealth("codex");
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, health: health);

        var choice = await policy.ChooseAsync(Lead("codex", attempt, reserve: "dsh"), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("dsh", null, RouteReasons.LeadFallback),
            (choice.Route.Worker, choice.Route.Model, choice.Route.Reason));
    }

    [Fact]
    public async Task An_unavailable_lead_without_an_available_reserve_goes_on_as_planned()
    {
        var health = new ScriptedHealth("claude", "codex");
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, health: health);

        var noReserve = await policy.ChooseAsync(Lead("claude"), CancellationToken.None);
        var reserveDown = await policy.ChooseAsync(Lead("claude", reserve: "codex"), CancellationToken.None);

        Assert.Equal(("claude", RouteReasons.Plan), (noReserve.Route.Worker, noReserve.Route.Reason));
        Assert.Equal(("claude", RouteReasons.Plan), (reserveDown.Route.Worker, reserveDown.Route.Reason));
    }

    [Fact]
    public async Task An_available_lead_is_not_replaced()
    {
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, health: new ScriptedHealth("dsh"));

        var choice = await policy.ChooseAsync(Lead("claude", reserve: "dsh"), CancellationToken.None);

        Assert.Equal(("claude", RouteReasons.Plan), (choice.Route.Worker, choice.Route.Reason));
    }

    /// <summary>A policy over a catalog whose `codex` has used 95% of its quota (spent: 10% must stay).</summary>
    private ModelPolicy SpentCodexPolicy(params string[] names)
    {
        var registry = new WorkerRegistry(names.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n })));
        var signals = new FixedSignals(new QuotaSignal("codex", 95, "week", null));
        return Build.ModelPolicy(_store, Options.Create(_options), _budget,
            Build.WorkerCatalog(registry, Options.Create(_options), signals));
    }

    private Task CreateRoutedJobAsync(bool autoWorkers) => CreateJobAsync(
        "job", new RouteDecision(false, "codex", null, null, true, "r", "rules", AutoWorkers: autoWorkers));

    [Fact]
    public async Task Subtask_of_a_spent_worker_goes_to_the_first_eligible_of_the_ranking()
    {
        await CreateRoutedJobAsync(autoWorkers: true);

        var choice = await SpentCodexPolicy("dsh", "codex", "claude").ChooseAsync(SubtaskCall("codex"), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("dsh", RouteReasons.QuotaSwap), (choice.Route.Worker, choice.Route.Reason));
        Assert.Equal("codex", choice.Route.PlannedWorker);
        Assert.True(choice.Route.Diverged);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("moderate", false)]
    [InlineData("complex", true)]
    public async Task Quota_swap_reaches_a_reserved_worker_only_for_a_complex_task(string? complexity, bool proceeds)
    {
        _options.Router.ComplexOnly = ["dsh"];
        await CreateJobAsync("job", new RouteDecision(false, "codex", null, null, true, "r", "rules", Complexity: complexity));

        var choice = await SpentCodexPolicy("dsh", "codex").ChooseAsync(SubtaskCall("codex"), CancellationToken.None);

        Assert.Equal(proceeds, choice.Proceed);
        if (proceeds)
            Assert.Equal("dsh", choice.Route.Worker);
    }

    [Theory]
    [InlineData("simple", false)]
    [InlineData("complex", true)]
    public async Task Claude_kept_for_complex_tasks_repairs_only_those(string complexity, bool proceeds)
    {
        _options.Router.ComplexOnly = ["claude"];
        await CreateJobAsync("job", new RouteDecision(false, "codex", null, null, true, "r", "rules", Complexity: complexity));

        Assert.Equal(proceeds, (await ChooseAsync(Repair(2, "claude"))).Proceed);
    }

    [Theory]
    [InlineData("simple", "gemini")]
    [InlineData("complex", "agy-gemini")]
    public async Task Escalation_lead_kept_for_complex_tasks_plans_only_those(string complexity, string expected)
    {
        _options.Router.ComplexOnly = ["agy-gemini"];
        _options.Lead.EscalationProvider = "agy-gemini";

        var choice = await ChooseAsync(Lead("gemini", attempt: 2) with { Complexity = complexity });

        Assert.Equal(expected, choice.Route.Worker);
    }

    [Fact]
    public async Task Subtask_of_a_spent_worker_without_an_alternative_stops_naming_the_quota()
    {
        await CreateRoutedJobAsync(autoWorkers: true);

        // `claude` is direct, so it never takes the swap.
        var choice = await SpentCodexPolicy("codex", "claude").ChooseAsync(SubtaskCall("codex"), CancellationToken.None);

        Assert.False(choice.Proceed);
        Assert.Contains("cota", choice.StopReason);
    }

    [Fact]
    public async Task Subtask_of_a_worker_named_in_the_request_keeps_it_even_when_spent()
    {
        await CreateRoutedJobAsync(autoWorkers: false);

        var choice = await SpentCodexPolicy("dsh", "codex", "claude").ChooseAsync(SubtaskCall("codex"), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("codex", RouteReasons.Plan), (choice.Route.Worker, choice.Route.Reason));
    }

    [Fact]
    public async Task Repair_by_a_spent_worker_goes_to_a_cross_model_one()
    {
        await CreateRoutedJobAsync(autoWorkers: true);

        var choice = await SpentCodexPolicy("dsh", "codex", "claude").ChooseAsync(Repair(1, "codex"), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("dsh", RouteReasons.QuotaSwap), (choice.Route.Worker, choice.Route.Reason));
    }

    [Fact]
    public async Task Repair_by_a_spent_worker_without_an_alternative_stops_naming_the_quota()
    {
        await CreateRoutedJobAsync(autoWorkers: true);

        var choice = await SpentCodexPolicy("codex", "claude").ChooseAsync(Repair(1, "codex"), CancellationToken.None);

        Assert.False(choice.Proceed);
        Assert.Contains("cota", choice.StopReason);
    }

    [Fact]
    public async Task Repair_by_a_worker_named_in_the_request_keeps_it_even_when_spent()
    {
        await CreateRoutedJobAsync(autoWorkers: false);

        var choice = await SpentCodexPolicy("dsh", "codex", "claude").ChooseAsync(Repair(1, "codex"), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(("codex", RouteReasons.Repair), (choice.Route.Worker, choice.Route.Reason));
    }

    private sealed class FixedSignals(params QuotaSignal[] quotas) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals(quotas, []));
    }

    private static Capataz.Core.Stats.RepairHistory HistoryWhereFails(string worker, string trigger, string? repo = null) =>
        new([new Capataz.Core.Stats.RepairArm(worker, trigger, 2, 10, 0, 0, 0, 0.2, 0.1, null, repo, DateTimeOffset.UtcNow)], 3);

    [Fact]
    public async Task Rung_2_never_cuts_claude_on_the_history_but_still_cuts_another_worker()
    {
        var history = new Capataz.Core.Stats.RepairHistory(
            [.. HistoryWhereFails("claude", "build_failed").Arms, .. HistoryWhereFails("codex", "build_failed").Arms], 3);
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, repairStats: new FixedStats(history));

        var claude = await policy.ChooseAsync(Repair(2, "claude"), CancellationToken.None);
        var codex = await policy.ChooseAsync(Repair(2, "codex"), CancellationToken.None);

        Assert.True(claude.Proceed);
        Assert.Equal("claude", claude.Route.Worker);
        Assert.False(codex.Proceed);
        Assert.NotNull(codex.StopReason);
    }

    [Fact]
    public async Task Rung_1_reads_the_history_of_the_repository_of_the_job()
    {
        await CreateJobAsync("job", new RouteDecision(false, "dsh", null, null, true, "r", "rules"));
        // Only the arm of this job's repository ("repo") says dsh fails, and it has enough runs of its own.
        var stats = new FixedStats(HistoryWhereFails("dsh", "build_failed", repo: Capataz.Core.Stats.ArmStatistics.RepoKey("repo")));
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, repairStats: stats);

        var choice = await policy.ChooseAsync(Repair(1, "dsh"), CancellationToken.None);

        Assert.False(choice.Proceed);
    }

    private sealed class FixedStats(Capataz.Core.Stats.RepairHistory history) : Capataz.Core.Stats.IRepairStats
    {
        public Task<Capataz.Core.Stats.RepairHistory> GetAsync(CancellationToken ct) => Task.FromResult(history);
    }

    /// <summary>Every worker is available except the ones given.</summary>
    [Fact]
    public async Task A_claude_reserve_lead_without_quota_does_not_take_over()
    {
        _options.Lead.EscalationProvider = "claude";
        _budget.RefuseClaude = true;
        var policy = Build.ModelPolicy(_store, Options.Create(_options), _budget, health: new ScriptedHealth("gemini"));

        var refused = await policy.ChooseAsync(Lead("gemini", attempt: 2, reserve: "claude"), CancellationToken.None);
        _budget.RefuseClaude = false;
        var allowed = await policy.ChooseAsync(Lead("gemini", reserve: "claude"), CancellationToken.None);

        Assert.Equal("gemini", refused.Route.Worker);
        Assert.Equal("claude", allowed.Route.Worker);
    }

    private sealed class ScriptedHealth(params string[] down) : IWorkerHealth
    {
        public bool IsAvailable(string worker, string? model = null) =>
            !down.Contains(worker, StringComparer.OrdinalIgnoreCase);

        public WorkerHealthStatus GetStatus(string worker, string? model = null) =>
            new(worker, IsAvailable(worker, model), 0, null, null, model);

        public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker, model);
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }
    }

    /// <summary>Answers what the test sets; by default everything is allowed.</summary>
    private sealed class ScriptedBudget : IBudgetGuard
    {
        public BudgetDecision? Worker { get; set; }
        public bool RefuseClaude { get; set; }
        public int ClaudeChecks { get; private set; }
        public (int Used, int Limit) Status { get; set; } = (0, 100);

        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(Worker ?? new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct)
        {
            ClaudeChecks++;
            return Task.FromResult(RefuseClaude
                ? new BudgetDecision(BudgetAction.Refuse, "claude", "no calls left")
                : new BudgetDecision(BudgetAction.Allow, "claude", null));
        }

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) => Task.FromResult(
            new BudgetStatus("2026-11", 0, null, 0, Status.Used, Status.Limit, Status.Used, null, false, Status.Used >= Status.Limit));
    }
}
