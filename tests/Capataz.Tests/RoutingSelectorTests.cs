using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Routing;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RoutingSelectorTests
{
    private sealed class Catalog(IReadOnlyList<WorkerEntry> entries, params WorkerExclusion[] excluded) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => entries;

        public WorkerEntry Get(string name) =>
            entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? WorkerDefaults.Resolve(name, new CapatazOptions());

        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct,
            int? promptTokens = null) =>
            Task.FromResult(new Eligibility(
                entries.Where(e => candidates.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList(),
                excluded.Where(e => candidates.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList()));
    }

    private sealed class Signals(IReadOnlyList<QuotaSignal>? quotas = null, IReadOnlyList<HistorySignal>? history = null) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals(quotas ?? [], history ?? []));
    }

    private sealed class Health(params string[] open) : IWorkerHealth
    {
        private bool Open(string worker) => open.Contains(worker, StringComparer.OrdinalIgnoreCase);
        public bool IsAvailable(string worker, string? model = null) => !Open(worker);
        public WorkerHealthStatus GetStatus(string worker, string? model = null) =>
            new(worker, !Open(worker), Open(worker) ? 3 : 0, null, Open(worker) ? "transient_infra" : null, model,
                Open(worker) ? CircuitState.Open : CircuitState.Closed);
        public bool TryAcquire(string worker, string? model = null) => !Open(worker);
        public void RecordSuccess(string worker, string? model = null) { }
        public void RecordFailure(string worker, string reason, string? model = null) { }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly CapatazOptions Defaults = new();
    private static WorkerEntry Real(string name) => WorkerDefaults.Resolve(name, Defaults);

    private static WorkerEntry Plain(string name, WorkerBilling billing, int costRank, string? quotaSource = null) =>
        new(name, name, billing, Shell: true, Network: true, Models: [], Efforts: [], CostRank: costRank,
            QuotaSource: quotaSource, NeedsPlan: false, Direct: false, CheapRepair: false, AnswersInPlace: false);

    private static UnifiedRouteSelector Selector(IWorkerCatalog catalog, IRouteSignals? signals = null,
        IQuotaReservations? reservations = null, IWorkerHealth? health = null, CapatazOptions? options = null) =>
        Build.UnifiedRouteSelector(catalog, Options.Create(options ?? new CapatazOptions()), signals, reservations, health,
            new FixedTime(new DateTimeOffset(2026, 12, 13, 3, 0, 0, TimeSpan.Zero)));

    private static RouteSelectionRequest Request(RouteAction action, params string[] candidates) =>
        new(action, "repo", candidates);

    [Fact]
    public async Task Plan_penalty_is_priced_by_the_lead_not_by_the_worker()
    {
        var claudeLead = new CapatazOptions();
        claudeLead.Lead.Provider = "claude";
        var geminiLead = new CapatazOptions();
        geminiLead.Lead.Provider = "gemini";

        async Task<RouteScoreBreakdown> DshUnder(CapatazOptions options) =>
            (await Selector(new Catalog([WorkerDefaults.Resolve("dsh", options)]), options: options)
                .SelectAsync(Request(RouteAction.Subtask, "dsh"), CancellationToken.None)).Ranked[0];

        var underClaude = await DshUnder(claudeLead);
        var underGemini = await DshUnder(geminiLead);

        // dsh pays money (its own λ), but its plan is made by the lead, at the lead's cost and price: claude unread is
        // the base price, gemini pays money like dsh.
        var md = claudeLead.Router.Multidimensional;
        var claudeRank = WorkerDefaults.Resolve("claude", claudeLead).CostRank / 100.0;
        var geminiRank = WorkerDefaults.Resolve("gemini", geminiLead).CostRank / 100.0;
        Assert.Equal(md.BaseShadowPrice * claudeRank, underClaude.PlanPenalty, 6);
        Assert.NotEqual(underClaude.ShadowPrice * claudeRank, underClaude.PlanPenalty, 6);
        Assert.Equal(underGemini.ShadowPrice * geminiRank, underGemini.PlanPenalty, 6);
        Assert.True(underGemini.PlanPenalty < underClaude.PlanPenalty);
        Assert.Equal(underClaude.TotalScore + underClaude.PlanPenalty,
            underClaude.QualityEstimate - underClaude.ShadowPrice * underClaude.EffectiveCost, 6);
    }

    [Fact]
    public void Quality_prior_takes_the_longest_part_of_the_model_then_the_worker_default()
    {
        var md = new MultidimensionalRoutingOptions();
        md.QualityPriors.Clear();
        md.QualityPriors["opencode"] = new() { ["*"] = 0.5, ["free"] = 0.45, ["openrouter/free"] = 0.48, ["nemotron"] = 0.56 };

        Assert.Equal(0.56, UnifiedRouteSelector.QualityPrior("opencode", "openrouter/nvidia/nemotron-3-ultra:free", md));
        Assert.Equal(0.48, UnifiedRouteSelector.QualityPrior("opencode", "openrouter/openrouter/free", md));
        Assert.Equal(0.5, UnifiedRouteSelector.QualityPrior("opencode", "openrouter/other/model", md));
        Assert.Equal(0.5, UnifiedRouteSelector.QualityPrior("OpenCode", null, md));
        Assert.Null(UnifiedRouteSelector.QualityPrior("dsh", "deepseek-flash", md));
    }

    [Fact]
    public async Task Configured_quality_prior_is_the_quality_of_the_candidate()
    {
        var options = new CapatazOptions();
        options.Router.Multidimensional.QualityPriors["claude"] = new() { ["sonnet"] = 0.8, ["opus"] = 0.9 };

        var result = await Selector(new Catalog([Real("claude")]), options: options)
            .SelectAsync(Request(RouteAction.Plan, "claude"), CancellationToken.None);

        // Plan weighs the medium effort (+0.03) on top of the configured prior; opus gets no extra tier bonus.
        var sonnet = result.Ranked.First(r => r.Candidate.Model == "sonnet" && r.Candidate.Effort == "medium");
        var opus = result.Ranked.First(r => r.Candidate.Model == "opus" && r.Candidate.Effort == "medium");
        Assert.Equal(0.83, sonnet.QualityEstimate, 6);
        Assert.Equal(0.93, opus.QualityEstimate, 6);
    }

    [Theory]
    [InlineData(RouteAction.Triage)]
    [InlineData(RouteAction.Subtask)]
    public async Task Free_models_cost_nothing_and_keep_the_order_of_the_list(RouteAction action)
    {
        // The opencode list is all :free models in order of preference; the second is not an "advanced" tier.
        var opencode = Real("opencode");
        Assert.True(opencode.Models.Count >= 2);
        Assert.All(opencode.Models, m => Assert.True(UnifiedRouteSelector.IsFreeModel(m)));

        var result = await Selector(new Catalog([opencode]))
            .SelectAsync(Request(action, "opencode"), CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal(opencode.Models[0], result.Selected!.Model);
        Assert.All(result.Ranked, r => Assert.Equal(0, r.BaseCost));
    }

    [Fact]
    public async Task Open_circuit_never_comes_back_even_when_nothing_else_is_left()
    {
        // The catalog hands codex back (as the old fallback did), but it is excluded with an open circuit.
        var catalog = new Catalog([Real("codex")], new WorkerExclusion("codex", WorkerExclusions.CircuitOpen));
        var result = await Selector(catalog).SelectAsync(Request(RouteAction.Direct, "codex"), CancellationToken.None);

        Assert.False(result.Found);
        Assert.Null(result.Selected);
        Assert.Equal(RouteBlockReasons.NoAvailableWorker, result.BlockReason);
    }

    [Fact]
    public async Task Spent_quota_never_comes_back_and_blocks_as_quota()
    {
        var catalog = new Catalog([Real("codex")], new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted));

        var result = await Selector(catalog).SelectAsync(Request(RouteAction.Subtask, "codex"), CancellationToken.None);

        Assert.False(result.Found);
        Assert.Equal(RouteBlockReasons.QuotaExhausted, result.BlockReason);
    }

    [Fact]
    public async Task Open_circuit_in_health_is_never_selected()
    {
        var catalog = new Catalog([Real("codex"), Real("claude")]);
        var health = new Health("codex");

        var result = await Selector(catalog, health: health)
            .SelectAsync(Request(RouteAction.Plan, "codex", "claude"), CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("claude", result.Selected!.Provider);
        Assert.DoesNotContain(result.Ranked, r => r.Candidate.Provider == "codex");
        Assert.Contains(result.Excluded, e => e is { Name: "codex", Reason: WorkerExclusions.CircuitOpen });

        var alone = await Selector(new Catalog([Real("codex")]), health: health)
            .SelectAsync(Request(RouteAction.Plan, "codex"), CancellationToken.None);
        Assert.False(alone.Found);
    }

    private sealed class ModelsResting(string worker) : IWorkerHealth
    {
        private bool Resting(string w, string? m) => m is not null && string.Equals(w, worker, StringComparison.OrdinalIgnoreCase);
        public bool IsAvailable(string w, string? model = null) => !Resting(w, model);
        public WorkerHealthStatus GetStatus(string w, string? model = null) =>
            new(w, !Resting(w, model), 0, null, null, model, Resting(w, model) ? CircuitState.Open : CircuitState.Closed);
        public bool TryAcquire(string w, string? model = null) => !Resting(w, model);
        public void RecordSuccess(string w, string? model = null) { }
        public void RecordFailure(string w, string reason, string? model = null) { }
    }

    [Fact]
    public async Task A_worker_whose_every_model_rests_is_reported_as_excluded()
    {
        var catalog = new Catalog([Real("dsh"), Real("claude")]);

        var result = await Selector(catalog, health: new ModelsResting("dsh"))
            .SelectAsync(Request(RouteAction.Triage, "dsh", "claude"), CancellationToken.None);

        Assert.DoesNotContain(result.Ranked, r => r.Candidate.Provider == "dsh");
        Assert.Contains(result.Excluded, e => e is { Name: "dsh", Reason: WorkerExclusions.CircuitOpen });
    }

    [Fact]
    public async Task Fourth_reservation_at_85_percent_blocks_the_next_direct_but_keeps_plan_and_repair()
    {
        var options = new CapatazOptions();
        var reservations = new QuotaReservations();
        var scope = QuotaScopes.For(options, "codex");
        var signals = new Signals([new QuotaSignal("codex", 85, "session", null)]);
        var catalog = new Catalog([Real("codex")]);
        var selector = Selector(catalog, signals, reservations, options: options);

        for (var i = 0; i < 3; i++)
            reservations.Reserve(scope, "codex", 0, new QuotaEstimate(2.0, 0.3));
        var third = await selector.SelectAsync(Request(RouteAction.Direct, "codex"), CancellationToken.None);
        Assert.True(third.Found); // 85 + 6 = 91, below the critical reserve

        reservations.Reserve(scope, "codex", 0, new QuotaEstimate(2.0, 0.3));
        var direct = await selector.SelectAsync(Request(RouteAction.Direct, "codex"), CancellationToken.None);
        Assert.False(direct.Found); // 85 + 8 = 93
        Assert.Equal(RouteBlockReasons.QuotaExhausted, direct.BlockReason);

        var plan = await selector.SelectAsync(Request(RouteAction.Plan, "codex"), CancellationToken.None);
        Assert.True(plan.Found);
        Assert.Equal("codex", plan.Selected!.Provider);

        var repair = await selector.SelectAsync(Request(RouteAction.Repair, "codex"), CancellationToken.None);
        Assert.True(repair.Found);
        Assert.Equal("codex", repair.Selected!.Provider);
    }

    [Fact]
    public async Task Review_picks_a_family_other_than_the_author()
    {
        var catalog = new Catalog([Real("codex"), Real("claude")]);
        var request = Request(RouteAction.Review, "codex", "claude") with { AuthorModelFamily = "openai" };

        var result = await Selector(catalog).SelectAsync(request, CancellationToken.None);

        Assert.True(result.Found);
        Assert.Equal("anthropic", result.Selected!.ModelFamily);
        Assert.All(result.Ranked, r => Assert.NotEqual("openai", r.Candidate.ModelFamily));
    }

    [Fact]
    public async Task Repair_raises_the_effort_first_and_changes_family_on_the_second_attempt()
    {
        var catalog = new Catalog([Real("codex"), Real("claude")]);
        var first = Request(RouteAction.Repair, "codex", "claude") with
        {
            Attempt = 1, PreviousProvider = "codex", PreviousModel = "gpt-6-luna", PreviousEffort = "low",
            AuthorModelFamily = "openai"
        };
        var selector = Selector(catalog);

        var one = await selector.SelectAsync(first, CancellationToken.None);
        Assert.True(one.Found);
        Assert.Equal("codex", one.Selected!.Provider);
        Assert.True(one.Selected.Effort is "medium" or "high");

        var two = await selector.SelectAsync(first with { Attempt = 2, PreviousEffort = one.Selected.Effort }, CancellationToken.None);
        Assert.True(two.Found);
        Assert.Equal("claude", two.Selected!.Provider);
        Assert.NotEqual("openai", two.Selected.ModelFamily);
    }

    [Fact]
    public async Task Cache_affinity_keeps_the_previous_tuple()
    {
        var catalog = new Catalog([Plain("a", WorkerBilling.Subscription, 30), Plain("b", WorkerBilling.Subscription, 30)]);
        var selector = Selector(catalog);

        var cold = await selector.SelectAsync(Request(RouteAction.Answer, "a", "b"), CancellationToken.None);
        Assert.Equal("a", cold.Selected!.Provider);

        var warm = await selector.SelectAsync(Request(RouteAction.Answer, "a", "b") with { PreviousProvider = "b" },
            CancellationToken.None);
        Assert.Equal("b", warm.Selected!.Provider);
        Assert.True(warm.Ranked[0].CacheBonus > 0);
        Assert.Equal(0, warm.Ranked.Single(r => r.Candidate.Provider == "a").CacheBonus);
    }

    [Fact]
    public async Task Needing_a_plan_makes_a_direct_change_dearer()
    {
        var catalog = new Catalog([Real("dsh")]);
        var selector = Selector(catalog);

        var planned = await selector.SelectAsync(Request(RouteAction.Direct, "dsh"), CancellationToken.None);
        var skipped = await selector.SelectAsync(Request(RouteAction.Direct, "dsh") with { PlanSkipSignals = true },
            CancellationToken.None);
        var plan = await selector.SelectAsync(Request(RouteAction.Plan, "dsh"), CancellationToken.None);

        var withPenalty = planned.Ranked.Single(r => r.Candidate.Model == "deepseek-flash");
        var withoutPenalty = skipped.Ranked.Single(r => r.Candidate.Model == "deepseek-flash");
        var asPlan = plan.Ranked.Single(r => r.Candidate.Model == "deepseek-flash");
        // The plan is a separate charge (priced by the lead); the worker's own cost does not change.
        Assert.Equal(withoutPenalty.EffectiveCost, withPenalty.EffectiveCost, 6);
        Assert.True(withPenalty.PlanPenalty > 0);
        Assert.Equal(0, withoutPenalty.PlanPenalty);
        Assert.Equal(0, asPlan.PlanPenalty);
        Assert.Equal(withPenalty.PlanPenalty, withoutPenalty.TotalScore - withPenalty.TotalScore, 6);
    }

    [Fact]
    public async Task Idle_subscription_attracts_the_work()
    {
        var catalog = new Catalog([Plain("pay", WorkerBilling.Money, 10), Plain("sub", WorkerBilling.Subscription, 60, "sub")]);

        var busy = new Signals([new QuotaSignal("sub", 30, "session", null, Elapsed: 0.3)]);
        var paid = await Selector(catalog, busy).SelectAsync(Request(RouteAction.Answer, "pay", "sub"), CancellationToken.None);
        Assert.Equal("pay", paid.Selected!.Provider);

        var idle = new Signals([new QuotaSignal("sub", 10, "session", null, UnderPace: true, Elapsed: 0.6)]);
        var taken = await Selector(catalog, idle).SelectAsync(Request(RouteAction.Answer, "pay", "sub"), CancellationToken.None);
        Assert.Equal("sub", taken.Selected!.Provider);
        Assert.Equal(Defaults.Router.Multidimensional.IdleShadowPrice, taken.Ranked[0].ShadowPrice, 6);
        Assert.Equal(1.0, taken.Ranked.Sum(r => r.Propensity), 6);
    }
}
