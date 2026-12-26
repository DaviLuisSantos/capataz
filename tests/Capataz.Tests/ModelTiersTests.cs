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

/// <summary>The tier picked for each kind of task, and the Anthropic lead, subtasks and selector that follow it.</summary>
public sealed class ModelTiersTests : IAsyncLifetime
{
    private const string Haiku = "claude-haiku-5-5", Sonnet = "claude-sonnet-5-6", Opus = "claude-opus-5-6";

    private readonly TempDir _data = new("capataz-tiers");
    private readonly CapatazOptions _options = new();
    private readonly NoClaudeBudget _budget = new();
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

    [Theory]
    [InlineData(ModelTaskKind.ShortText, null, 1, Haiku, null)]
    [InlineData(ModelTaskKind.ShortText, "complex", 1, Haiku, null)]
    [InlineData(ModelTaskKind.Chat, null, 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Answer, "trivial", 1, Haiku, "low")]
    [InlineData(ModelTaskKind.Answer, "simple", 1, Haiku, "medium")]
    [InlineData(ModelTaskKind.Answer, "moderate", 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Answer, null, 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Answer, "complex", 1, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Direct, "trivial", 1, Haiku, "low")]
    [InlineData(ModelTaskKind.Direct, "simple", 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Direct, "moderate", 1, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Direct, "complex", 1, Sonnet, "high")]
    [InlineData(ModelTaskKind.Subtask, "trivial", 1, Haiku, "low")]
    [InlineData(ModelTaskKind.Subtask, "simple", 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Subtask, "moderate", 1, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Subtask, null, 1, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Subtask, " COMPLEX ", 1, Sonnet, "high")]
    [InlineData(ModelTaskKind.Plan, "trivial", 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Plan, "simple", 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.Plan, "moderate", 1, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Plan, null, 1, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Plan, "complex", 1, Opus, "high")]
    [InlineData(ModelTaskKind.RepairRung1, "complex", 1, Sonnet, "low")]
    [InlineData(ModelTaskKind.RepairRung2, "trivial", 1, Sonnet, "high")]
    // From the second attempt, code and plans go up.
    [InlineData(ModelTaskKind.Direct, "trivial", 2, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Subtask, "trivial", 2, Sonnet, "medium")]
    [InlineData(ModelTaskKind.Subtask, "simple", 2, Sonnet, "high")]
    [InlineData(ModelTaskKind.Subtask, "moderate", 2, Sonnet, "high")]
    [InlineData(ModelTaskKind.Subtask, "complex", 3, Sonnet, "high")]
    [InlineData(ModelTaskKind.Plan, "trivial", 2, Opus, "high")]
    public void Anthropic_follows_the_task_its_complexity_and_the_attempt(
        ModelTaskKind kind, string? complexity, int attempt, string model, string? effort)
    {
        var pick = ModelTiers.Pick("anthropic", kind, complexity, attempt, new CapatazOptions());

        Assert.Equal((model, effort), (pick.Model, pick.Effort));
    }

    [Theory]
    [InlineData("trivial", 4000, Haiku, "low")]
    [InlineData("simple", 4001, Sonnet, "medium")]
    [InlineData("simple", null, Sonnet, "medium")]
    [InlineData(null, 2000, Haiku, "low")]
    [InlineData(null, 2001, Sonnet, "medium")]
    [InlineData("moderate", 100, Sonnet, "medium")]
    [InlineData("complex", 100, Sonnet, "high")]
    [InlineData("trivial", 16000, Sonnet, "medium")]
    [InlineData("trivial", 16001, Sonnet, "high")]
    public void A_review_also_follows_the_size_of_the_diff(string? complexity, int? diffChars, string model, string effort)
    {
        var pick = ModelTiers.Pick("anthropic", ModelTaskKind.Review, complexity, 1, new CapatazOptions(), diffChars);

        Assert.Equal((model, effort), (pick.Model, pick.Effort));
    }

    [Fact]
    public void No_automatic_effort_goes_above_high()
    {
        string?[] complexities = [null, .. Complexities.All];
        var efforts =
            from kind in Enum.GetValues<ModelTaskKind>()
            from complexity in complexities
            from attempt in new[] { 1, 2, 3 }
            select ModelTiers.Pick("anthropic", kind, complexity, attempt, new CapatazOptions(), 100_000).Effort;

        Assert.All(efforts, e => Assert.Contains(e, new[] { null, "low", "medium", "high" }));
        Assert.Equal(["low", "medium", "high"], WorkerDefaults.Resolve("anthropic", new CapatazOptions()).Efforts);
        Assert.Equal(["haiku", "sonnet"], WorkerDefaults.Resolve("anthropic", new CapatazOptions()).Models);
    }

    [Fact]
    public void With_the_automatic_choice_off_every_task_gets_the_main_model()
    {
        var options = new CapatazOptions { Anthropic = { AutoSelectModel = false, Model = "main" } };

        Assert.False(ModelTiers.IsAutoEnabled("anthropic", options));
        Assert.All(Enum.GetValues<ModelTaskKind>(), kind =>
            Assert.Equal(new TierChoice(ModelTier.Strong, "main", null), ModelTiers.Pick("anthropic", kind, "trivial", 1, options)));
        Assert.Equal("main", options.Anthropic.EffectiveTextModel());

        options.Anthropic.TextModel = "text";
        Assert.Equal("text", options.Anthropic.EffectiveTextModel());
        Assert.Equal("main", ModelTiers.Pick("anthropic", ModelTaskKind.Subtask, "trivial", 1, options).Model);
    }

    [Fact]
    public void The_text_model_takes_the_place_of_the_fast_one()
    {
        var options = new CapatazOptions { Anthropic = { TextModel = " text " } };

        Assert.Equal("text", ModelTiers.Pick("anthropic", ModelTaskKind.ShortText, null, 1, options).Model);
        Assert.Equal(new ProviderTierModels("text", Sonnet, Opus), ModelTiers.ModelsFor("anthropic", options));
    }

    [Theory]
    [InlineData("anthropic", false, Haiku, Sonnet, Opus)]
    [InlineData(" Claude ", false, "haiku", "sonnet", "opus")]
    [InlineData("gemini", false, "gemini-3.5-flash-lite", "gemini-4-hydrogen", "gemini-4-carbon")]
    [InlineData("gemini", true, "gemini-3.5-flash-lite", "gemini-4-hydrogen", "gemini-4-hydrogen")]
    [InlineData("codex", false, "gpt-6-luna", "gpt-6-luna", "gpt-5.6-terra")]
    [InlineData("dsh", false, "deepseek-flash", "deepseek-flash", "deepseek-v4-pro")]
    public void Each_provider_has_its_models(string provider, bool freeTier, string fast, string balanced, string strong)
    {
        var options = new CapatazOptions { Gemini = { FreeTierOnly = freeTier } };

        Assert.Equal(new ProviderTierModels(fast, balanced, strong), ModelTiers.ModelsFor(provider, options));
    }

    [Fact]
    public void A_provider_without_tiers_gets_no_model()
    {
        Assert.Null(ModelTiers.ModelsFor("opencode", _options));
        Assert.False(ModelTiers.IsAutoEnabled("opencode", _options));
        Assert.Null(ModelTiers.Pick("opencode", ModelTaskKind.Subtask, "complex", 1, _options).Model);
    }

    [Theory]
    [InlineData("simple", Sonnet, "low")]
    [InlineData(null, Sonnet, "medium")]
    [InlineData("complex", Opus, "high")]
    public void The_first_attempt_of_the_anthropic_lead_takes_the_tier_of_the_plan(string? complexity, string model, string effort)
    {
        // The public entry point of LeadSelector.ComplexityTier.
        var tier = JobRunner.ComplexityTier(_options, "anthropic", complexity);

        Assert.Equal((model, effort), (tier?.Model, tier?.Effort));
    }

    [Theory]
    [InlineData("simple", 1, Sonnet, "low", RouteReasons.Plan)]
    [InlineData("complex", 1, Opus, "high", RouteReasons.Plan)]
    [InlineData("simple", 2, Opus, "high", RouteReasons.EscalationModel)]
    public async Task The_anthropic_lead_never_uses_the_claude_calls(
        string complexity, int attempt, string model, string effort, string reason)
    {
        var choice = await ChooseAsync(new PolicyRequest(CallRole.Lead, "job", null, attempt, 0, "anthropic", null, null, [],
            false, RouteReasons.Plan, Complexity: complexity));

        Assert.True(choice.Proceed, choice.StopReason);
        Assert.Equal(("anthropic", model, effort, reason),
            (choice.Route.Worker, choice.Route.Model, choice.Route.Effort, choice.Route.Reason));
        Assert.Equal(0, _budget.ClaudeChecks);
    }

    [Theory]
    [InlineData("trivial", 1, Haiku, "low")]
    [InlineData("moderate", 1, Sonnet, "medium")]
    [InlineData("moderate", 2, Sonnet, "high")]
    [InlineData("complex", 1, Sonnet, "high")]
    public async Task The_tier_replaces_the_model_the_router_guessed(string complexity, int attempt, string model, string effort)
    {
        await CreateJobAsync(new RouteDecision(false, "anthropic", "router-model", "max", true, "r", "haiku", Complexity: complexity));

        var choice = await ChooseAsync(Subtask(attempt));

        Assert.True(choice.Proceed, choice.StopReason);
        Assert.Equal(("anthropic", model, effort), (choice.Route.Worker, choice.Route.Model, choice.Route.Effort));
        Assert.Equal(0, _budget.ClaudeChecks);
    }

    [Theory]
    [InlineData(true, true, true, "named-model", "max")]
    [InlineData(true, true, false, "named-model", "max")]
    [InlineData(true, false, true, Sonnet, "max")] // only the effort was named
    [InlineData(false, false, false, "named-model", "max")] // automatic choice off
    public async Task What_the_request_named_is_kept(bool auto, bool modelPinned, bool effortPinned, string model, string effort)
    {
        _options.Anthropic.AutoSelectModel = auto;
        await CreateJobAsync(new RouteDecision(false, "anthropic", "named-model", "max", true, "r", "haiku",
            Complexity: "moderate", ModelPinned: modelPinned, EffortPinned: effortPinned));

        var choice = await ChooseAsync(Subtask(1));

        Assert.Equal((model, effort), (choice.Route.Model, choice.Route.Effort));
    }

    [Theory]
    [InlineData("trivial", "haiku")]
    [InlineData("simple", "sonnet")]
    [InlineData("moderate", "sonnet")]
    [InlineData("complex", "haiku")]
    public async Task The_unified_selector_takes_the_model_of_the_complexity(string complexity, string model)
    {
        var selector = Build.UnifiedRouteSelector(new AnthropicCatalog(), Options.Create(_options));

        var result = await selector.SelectAsync(
            new RouteSelectionRequest(RouteAction.Subtask, "repo", ["anthropic"], Complexity: complexity), CancellationToken.None);

        Assert.True(result.Found, result.Reason);
        Assert.Equal(model, result.Selected!.Model);
        Assert.All(result.Ranked, r => Assert.DoesNotContain(r.Candidate.Effort, new[] { "xhigh", "max" }));
    }

    [Theory]
    [InlineData("gemini", ModelTaskKind.ShortText, null, 1, "gemini-3.5-flash-lite", null)]
    [InlineData("gemini", ModelTaskKind.Subtask, "trivial", 1, "gemini-3.5-flash-lite", null)]
    [InlineData("gemini", ModelTaskKind.Subtask, "moderate", 1, "gemini-4-hydrogen", null)]
    [InlineData("gemini", ModelTaskKind.Subtask, "complex", 1, "gemini-4-carbon", null)]
    [InlineData("gemini", ModelTaskKind.Subtask, "simple", 2, "gemini-4-carbon", null)]
    [InlineData("codex", ModelTaskKind.ShortText, null, 1, "gpt-6-luna", null)]
    [InlineData("codex", ModelTaskKind.Subtask, "trivial", 1, "gpt-6-luna", "low")]
    [InlineData("codex", ModelTaskKind.Subtask, "moderate", 1, "gpt-6-luna", "medium")]
    [InlineData("codex", ModelTaskKind.Subtask, "complex", 1, "gpt-5.6-terra", "high")]
    [InlineData("codex", ModelTaskKind.Subtask, "simple", 2, "gpt-5.6-terra", "high")]
    [InlineData("dsh", ModelTaskKind.ShortText, null, 1, "deepseek-flash", null)]
    [InlineData("dsh", ModelTaskKind.Subtask, "trivial", 1, "deepseek-flash", null)]
    [InlineData("dsh", ModelTaskKind.Subtask, "moderate", 1, "deepseek-flash", null)]
    [InlineData("dsh", ModelTaskKind.Subtask, "complex", 1, "deepseek-v4-pro", null)]
    [InlineData("dsh", ModelTaskKind.Subtask, "simple", 2, "deepseek-v4-pro", null)]
    [InlineData("claude", ModelTaskKind.ShortText, null, 1, "haiku", null)]
    [InlineData("claude", ModelTaskKind.Subtask, "trivial", 1, "haiku", "low")]
    [InlineData("claude", ModelTaskKind.Subtask, "moderate", 1, "sonnet", "medium")]
    [InlineData("claude", ModelTaskKind.Subtask, "complex", 1, "opus", "high")]
    [InlineData("claude", ModelTaskKind.Subtask, "simple", 2, "opus", "high")]
    public void Every_provider_follows_the_task_with_the_efforts_it_supports(
        string provider, ModelTaskKind kind, string? complexity, int attempt, string model, string? effort)
    {
        var pick = ModelTiers.Pick(provider, kind, complexity, attempt, new CapatazOptions());

        Assert.Equal((model, effort), (pick.Model, pick.Effort));
    }

    [Fact]
    public void The_free_tier_of_gemini_never_picks_the_paid_model()
    {
        var options = new CapatazOptions { Gemini = { FreeTierOnly = true } };
        string?[] complexities = [null, .. Complexities.All];
        var picks =
            (from kind in Enum.GetValues<ModelTaskKind>()
             from complexity in complexities
             from attempt in new[] { 1, 2, 3 }
             select ModelTiers.Pick("gemini", kind, complexity, attempt, options, 100_000)).ToList();

        Assert.All(picks, p => Assert.Contains(p.Model, new[] { "gemini-3.5-flash-lite", "gemini-4-hydrogen" }));
        Assert.All(picks, p => Assert.Null(p.Effort));
        Assert.Contains(picks, p => p is { Tier: ModelTier.Strong, Model: "gemini-4-hydrogen" });
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("codex")]
    [InlineData("dsh")]
    [InlineData("claude")]
    public void The_router_switch_and_the_anthropic_one_are_independent(string provider)
    {
        var routerOff = new CapatazOptions { Router = { AutoSelectModel = false } };
        Assert.False(ModelTiers.IsAutoEnabled(provider, routerOff));
        Assert.All(Enum.GetValues<ModelTaskKind>(), kind => Assert.Equal(
            new TierChoice(ModelTier.Balanced, null, null), ModelTiers.Pick(provider, kind, "complex", 1, routerOff)));
        Assert.True(ModelTiers.IsAutoEnabled("anthropic", routerOff));
        Assert.Equal(Haiku, ModelTiers.Pick("anthropic", ModelTaskKind.Subtask, "trivial", 1, routerOff).Model);

        var anthropicOff = new CapatazOptions { Anthropic = { AutoSelectModel = false } };
        Assert.True(ModelTiers.IsAutoEnabled(provider, anthropicOff));
        Assert.False(ModelTiers.IsAutoEnabled("anthropic", anthropicOff));
    }

    [Theory]
    [InlineData("gemini", "simple", 1, "gemini-4-hydrogen", null, RouteReasons.Plan)]
    [InlineData("gemini", "complex", 1, "gemini-4-carbon", null, RouteReasons.Plan)]
    [InlineData("gemini", "simple", 2, "gemini-4-carbon", null, RouteReasons.EscalationModel)]
    [InlineData("codex", "simple", 1, "gpt-6-luna", "low", RouteReasons.Plan)]
    [InlineData("codex", "complex", 1, "gpt-5.6-terra", "high", RouteReasons.Plan)]
    [InlineData("codex", "simple", 2, "gpt-5.6-terra", "high", RouteReasons.EscalationModel)]
    [InlineData("dsh", "simple", 1, "deepseek-flash", null, RouteReasons.Plan)]
    [InlineData("dsh", "complex", 1, "deepseek-v4-pro", null, RouteReasons.Plan)]
    [InlineData("dsh", "simple", 2, "deepseek-v4-pro", null, RouteReasons.EscalationModel)]
    public async Task The_policy_picks_the_tier_of_the_other_leads(
        string lead, string complexity, int attempt, string model, string? effort, string reason)
    {
        // LeadSelector.ComplexityTier leaves these leads to the policy.
        Assert.Null(JobRunner.ComplexityTier(_options, lead, complexity));

        var choice = await ChooseAsync(Lead(lead, complexity, attempt));

        Assert.True(choice.Proceed, choice.StopReason);
        Assert.Equal((lead, model, effort, reason),
            (choice.Route.Worker, choice.Route.Model, choice.Route.Effort, choice.Route.Reason));
        Assert.Equal(0, _budget.ClaudeChecks);
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("codex")]
    [InlineData("dsh")]
    public async Task With_the_router_switch_off_the_other_leads_keep_their_own_model(string lead)
    {
        _options.Router.AutoSelectModel = false;

        var choice = await ChooseAsync(Lead(lead, "complex", 1));

        Assert.True(choice.Proceed, choice.StopReason);
        Assert.Equal(lead, choice.Route.Worker);
        Assert.Null(choice.Route.Model);
        Assert.Null(choice.Route.Effort);
    }

    [Theory]
    [InlineData("gemini", "trivial", "gemini-3.5-flash-lite", null)]
    [InlineData("gemini", "moderate", "gemini-4-hydrogen", null)]
    [InlineData("gemini", "complex", "gemini-4-carbon", null)]
    [InlineData("codex", "trivial", "gpt-6-luna", "low")]
    [InlineData("codex", "moderate", "gpt-6-luna", "medium")]
    [InlineData("codex", "complex", "gpt-5.6-terra", "high")]
    [InlineData("dsh", "trivial", "deepseek-flash", null)]
    [InlineData("dsh", "moderate", "deepseek-flash", null)]
    [InlineData("dsh", "complex", "deepseek-v4-pro", null)]
    [InlineData("claude", "trivial", "haiku", "low")]
    [InlineData("claude", "moderate", "sonnet", "medium")]
    [InlineData("claude", "complex", "opus", "high")]
    public async Task The_subtask_of_every_provider_takes_the_tier_of_its_complexity(
        string worker, string complexity, string model, string? effort)
    {
        await CreateJobAsync(new RouteDecision(false, worker, "router-model", null, true, "r", "haiku", Complexity: complexity));

        var choice = await ChooseAsync(Subtask(1, worker));

        Assert.True(choice.Proceed, choice.StopReason);
        Assert.Equal((worker, model, effort), (choice.Route.Worker, choice.Route.Model, choice.Route.Effort));
    }

    [Theory]
    [InlineData("gemini", true, true)]
    [InlineData("codex", true, true)]
    [InlineData("dsh", true, true)]
    [InlineData("claude", true, true)]
    // Not pinned, with the automatic choice off.
    [InlineData("gemini", false, false)]
    [InlineData("codex", false, false)]
    [InlineData("dsh", false, false)]
    [InlineData("claude", false, false)]
    public async Task The_subtask_of_every_provider_keeps_a_pinned_model_and_any_model_with_the_switch_off(
        string worker, bool auto, bool pinned)
    {
        _options.Router.AutoSelectModel = auto;
        await CreateJobAsync(new RouteDecision(false, worker, "named-model", "low", true, "r", "haiku",
            Complexity: "complex", ModelPinned: pinned));

        var choice = await ChooseAsync(Subtask(1, worker));

        Assert.True(choice.Proceed, choice.StopReason);
        Assert.Equal((worker, "named-model", "low"), (choice.Route.Worker, choice.Route.Model, choice.Route.Effort));
    }

    private Task<PolicyChoice> ChooseAsync(PolicyRequest request) =>
        Build.ModelPolicy(_store, Options.Create(_options), _budget).ChooseAsync(request, CancellationToken.None);

    private static PolicyRequest Lead(string lead, string complexity, int attempt) =>
        new(CallRole.Lead, "job", null, attempt, 0, lead, null, null, [], false, RouteReasons.Plan, Complexity: complexity);

    private static PolicyRequest Subtask(int attempt, string worker = "anthropic") =>
        new(CallRole.Subtask, "job", "A", attempt, 0, worker, null, null, [worker], false, RouteReasons.Plan);

    private Task CreateJobAsync(RouteDecision decision) => _store.AppendAsync(
        "job", JobEventTypes.JobCreated,
        new JobCreated("repo", "Do it", null, null, ["anthropic"], "HEAD", "abc", false, Decision: decision),
        new EventScope("job", null));

    private sealed class AnthropicCatalog : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => [Get("anthropic")];

        public WorkerEntry Get(string name) => WorkerDefaults.Resolve(name, new CapatazOptions());

        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct,
            int? promptTokens = null) => Task.FromResult(new Eligibility([.. candidates.Select(Get)], []));
    }

    /// <summary>Allows every worker and has no call of the Claude subscription left.</summary>
    private sealed class NoClaudeBudget : IBudgetGuard
    {
        public int ClaudeChecks { get; private set; }

        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct)
        {
            ClaudeChecks++;
            return Task.FromResult(new BudgetDecision(BudgetAction.Refuse, "claude", "no calls left"));
        }

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-12", 0, null, 0, 1, 1, 1, null, false, true));
    }
}
