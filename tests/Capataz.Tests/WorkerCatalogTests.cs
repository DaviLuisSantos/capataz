using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class WorkerCatalogTests
{
    private class Fake(string name) : IWorker
    {
        public string Name => name;

        public Task<WorkerResult> RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null) =>
            throw new NotSupportedException();
    }

    private sealed class MissingCli(string name) : Fake(name), IExecutableWorker
    {
        public string Executable => "capataz-no-such-executable";
    }

    private sealed class Signals(params QuotaSignal[] quotas) : IRouteSignals
    {
        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals(quotas, []));
    }

    private sealed class Budget(bool money = false, bool claude = false) : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) => throw new NotSupportedException();

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-11", 0, null, 0, 0, null, 0, null, money, claude));
    }

    private static readonly string[] All = ["dsh", "codex", "claude"];

    private static WorkerCatalog Catalog(CapatazOptions? options = null, IRouteSignals? signals = null,
        IBudgetGuard? budget = null, params IWorker[] workers) =>
        Build.WorkerCatalog(new WorkerRegistry(workers.Length > 0 ? workers : [new Fake("claude"), new Fake("codex"), new Fake("dsh")]),
            Options.Create(options ?? new CapatazOptions()), signals, budget);

    private static Task<Eligibility> Eligible(WorkerCatalog catalog, IReadOnlyList<string> candidates, bool forceClaude = false) =>
        catalog.EligibleAsync(candidates, forceClaude, CancellationToken.None);

    private static QuotaSignal Quota(string worker, double used) => new(worker, used, "week", null);

    /// <summary>Quota left, but used too fast: only the pace is over the avoid level.</summary>
    private static QuotaSignal OverPace(string worker) => new(worker, 80, "week", null, 95);

    [Fact]
    public void AllFollowsTheConfiguredOrder()
    {
        Assert.Equal(["codex", "dsh", "claude"], Catalog().All.Select(w => w.Name));
    }

    [Fact]
    public void AllListsTheRegisteredWorkersByCostRankWithoutAnOrder()
    {
        var options = new CapatazOptions();
        options.Router.Order.Clear();
        Assert.Equal(All, Catalog(options).All.Select(w => w.Name));
    }

    [Fact]
    public async Task UnregisteredWorkerIsExcluded()
    {
        var result = await Eligible(Catalog(), ["codex", "ghost"]);

        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("ghost", WorkerExclusions.NotRegistered)], result.Excluded);
    }

    [Fact]
    public async Task WorkerWithoutExecutableIsExcludedAndNeverComesBack()
    {
        var catalog = Catalog(workers: [new MissingCli("codex")]);

        var result = await Eligible(catalog, ["codex"]);

        Assert.Empty(result.Eligible);
        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.NoExecutable)], result.Excluded);
    }

    [Fact]
    public async Task WorkerOutOfQuotaIsExcluded()
    {
        var catalog = Catalog(signals: new Signals(Quota("codex", 90), Quota("claude", 89)));

        var result = await Eligible(catalog, All);

        Assert.Equal(["dsh", "claude"], result.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted)], result.Excluded);
    }

    [Fact]
    public async Task PaceCreditNeverLetsANearlyEmptyWindowThrough()
    {
        // 92% really used, but 73% of the week gone: the pace credit brings it to 87, under the avoid level of 88.
        var options = new CapatazOptions { Router = { AvoidAtPercent = 88 } };
        var pacedDown = new QuotaSignal("codex", 92.1, "week", null, 87.0);
        var catalog = Catalog(options, new Signals(pacedDown));

        var result = await Eligible(catalog, ["codex", "dsh"]);

        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted)], result.Excluded);

        options.Router.MinRemainingPercent = 0;
        var off = await Eligible(Catalog(options, new Signals(pacedDown)), ["codex", "dsh"]);
        Assert.Contains(off.Eligible, w => w.Name == "codex");
    }

    [Fact]
    public async Task QuotaFollowsTheQuotaSource()
    {
        var options = new CapatazOptions { Workers = { ["other"] = new WorkerEntryOptions { QuotaSource = "codex" } } };
        var catalog = Catalog(options, new Signals(Quota("codex", 95)), null, new Fake("other"), new Fake("dsh"));

        var result = await Eligible(catalog, ["other", "dsh"]);

        Assert.Equal([new WorkerExclusion("other", WorkerExclusions.QuotaExhausted)], result.Excluded);
    }

    [Fact]
    public async Task BlockedBudgetExcludesMoneyWorkersAndClaude()
    {
        var catalog = Catalog(budget: new Budget(money: true, claude: true));

        var result = await Eligible(catalog, All);

        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Equal(
            [new WorkerExclusion("dsh", WorkerExclusions.Budget), new WorkerExclusion("claude", WorkerExclusions.Budget)],
            result.Excluded);
    }

    [Fact]
    public async Task ForceClaudeIgnoresTheClaudeBudget()
    {
        var catalog = Catalog(budget: new Budget(claude: true));

        var result = await Eligible(catalog, All, forceClaude: true);

        Assert.Equal(All, result.Eligible.Select(w => w.Name));
        Assert.Empty(result.Excluded);
    }

    [Fact]
    public async Task LimitedWorkersComeBackWhenNoneWouldBeLeft()
    {
        var catalog = Catalog(signals: new Signals(OverPace("codex"), Quota("claude", 100)), budget: new Budget(money: true));

        var result = await Eligible(catalog, ["dsh", "codex", "claude", "ghost"]);

        // The spent quota of claude does not come back with them.
        Assert.Equal(["dsh", "codex"], result.Eligible.Select(w => w.Name));
        Assert.Equal(
            [new WorkerExclusion("claude", WorkerExclusions.QuotaExhausted), new WorkerExclusion("ghost", WorkerExclusions.NotRegistered)],
            result.Excluded);
    }

    [Fact]
    public void ConfigurationOverridesTheDefaultsFieldByField()
    {
        var options = new CapatazOptions
        {
            Workers = { ["CODEX"] = new WorkerEntryOptions { Billing = "money", CostRank = 1, Network = true } },
        };

        var catalog = Catalog(options);
        var codex = catalog.Get("codex");

        Assert.Equal(WorkerBilling.Money, codex.Billing);
        Assert.True(codex.Network);
        Assert.Equal("codex", codex.QuotaSource);
        Assert.True(codex.AnswersInPlace);
        Assert.Equal("codex", catalog.All[0].Name);
    }

    [Fact]
    public async Task RegisteredWorkerOutsideTheCatalogGetsASyntheticEntry()
    {
        var catalog = Catalog(workers: [new Fake("fake")]);

        var entry = Assert.Single((await Eligible(catalog, ["fake"])).Eligible);

        Assert.Equal("fake", entry.Name);
        Assert.Equal(WorkerBilling.Subscription, entry.Billing);
        Assert.Equal(50, entry.CostRank);
        Assert.Null(entry.QuotaSource);
        Assert.False(entry.Shell || entry.Network || entry.NeedsPlan || entry.Direct || entry.CheapRepair || entry.AnswersInPlace);
    }

    [Fact]
    public async Task OpenCircuitExcludesWorkerUntilCooldownOrWhenNoOtherRemains()
    {
        var health = Build.WorkerHealthTracker(Options.Create(new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 1, CooldownSeconds = 300 },
        }));
        health.RecordFailure("dsh", "worker timed out");

        var catalog = Build.WorkerCatalog(
            new WorkerRegistry([new Fake("dsh"), new Fake("codex")]),
            Options.Create(new CapatazOptions()),
            health: health);

        var result = await catalog.EligibleAsync(["dsh", "codex"], forceClaude: false, CancellationToken.None);
        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("dsh", WorkerExclusions.CircuitOpen)], result.Excluded);

        var single = await catalog.EligibleAsync(["dsh"], forceClaude: false, CancellationToken.None);
        Assert.Empty(single.Eligible);
        Assert.Equal([new WorkerExclusion("dsh", WorkerExclusions.CircuitOpen)], single.Excluded);
    }

    [Fact]
    public async Task OpenCircuitStaysExcludedWhileQuotaLimitedOnesComeBack()
    {
        var health = Build.WorkerHealthTracker(Options.Create(new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 1, CooldownSeconds = 300 },
        }));
        health.RecordFailure("dsh", "worker timed out");
        var catalog = Build.WorkerCatalog(
            new WorkerRegistry([new Fake("dsh"), new Fake("codex")]),
            Options.Create(new CapatazOptions()),
            new Signals(OverPace("codex")),
            health: health);

        var result = await catalog.EligibleAsync(["dsh", "codex"], false, CancellationToken.None);

        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("dsh", WorkerExclusions.CircuitOpen)], result.Excluded);
    }

    private static WorkerCatalog GeminiCatalog(bool enabled, string? key) => Build.WorkerCatalog(
        new WorkerRegistry([new Fake("gemini"), new Fake("codex")]),
        Options.Create(new CapatazOptions { Gemini = { Enabled = enabled } }),
        env: _ => key);

    [Theory]
    [InlineData(false, "k")]
    [InlineData(true, "")]
    [InlineData(true, null)]
    public async Task GeminiWithoutEnableOrKeyIsDisabled(bool enabled, string? key)
    {
        var result = await GeminiCatalog(enabled, key).EligibleAsync(["gemini", "codex"], false, CancellationToken.None);

        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Contains(new WorkerExclusion("gemini", WorkerExclusions.Disabled), result.Excluded);

        var single = await GeminiCatalog(enabled, key).EligibleAsync(["gemini"], false, CancellationToken.None);
        Assert.Empty(single.Eligible);
    }

    [Fact]
    public async Task GeminiWithKeyAndEnabledIsEligible()
    {
        var result = await GeminiCatalog(true, "k").EligibleAsync(["gemini", "codex"], false, CancellationToken.None);

        Assert.Equal(["gemini", "codex"], result.Eligible.Select(w => w.Name));
    }

    [Fact]
    public async Task OpenCodeWithAModelOutsideOpenRouterNeedsNoKey()
    {
        var catalog = Build.WorkerCatalog(
            new WorkerRegistry([new Fake("opencode")]),
            Options.Create(new CapatazOptions { OpenCode = { Enabled = true, Models = ["opencode/big-pickle"] } }),
            env: _ => null);

        var result = await catalog.EligibleAsync(["opencode"], false, CancellationToken.None);

        Assert.Equal(["opencode"], result.Eligible.Select(w => w.Name));
    }

    private static WorkerCatalog OpenCodeCatalog(bool enabled, string? key) => Build.WorkerCatalog(
        new WorkerRegistry([new Fake("opencode"), new Fake("codex")]),
        Options.Create(new CapatazOptions { OpenCode = { Enabled = enabled } }),
        env: name => name == "OPENROUTER_API_KEY" ? key : null);

    [Theory]
    [InlineData(false, "k")]
    [InlineData(true, "")]
    [InlineData(true, null)]
    public async Task OpenCodeWithoutEnableOrKeyIsDisabled(bool enabled, string? key)
    {
        var result = await OpenCodeCatalog(enabled, key).EligibleAsync(["opencode", "codex"], false, CancellationToken.None);

        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Contains(new WorkerExclusion("opencode", WorkerExclusions.Disabled), result.Excluded);
    }

    [Fact]
    public async Task OpenCodeWithKeyAndEnabledIsEligible()
    {
        var result = await OpenCodeCatalog(true, "k").EligibleAsync(["opencode", "codex"], false, CancellationToken.None);

        Assert.Equal(["opencode", "codex"], result.Eligible.Select(w => w.Name));
    }

    [Fact]
    public void OpenCodeEntryFollowsItsOptions()
    {
        var options = new CapatazOptions { OpenCode = { Enabled = true, MaxContextTokens = 64_000 } };

        var entry = WorkerDefaults.Resolve("opencode", options);

        // Default OpenCode models are all free (:free / openrouter/free): the entry is Free (FF-T05).
        Assert.Equal(WorkerBilling.Free, entry.Billing);
        Assert.Equal("openrouter", entry.QuotaSource);
        Assert.Equal(5, entry.CostRank);
        Assert.Equal(options.OpenCode.Models, entry.Models);
        Assert.Equal("nvidia", entry.ModelFamily);
        Assert.Equal(64_000, entry.MaxContextTokens);
        Assert.True(entry.Shell && entry.Network && entry.NeedsPlan && entry.CheapRepair && entry.AnswersInPlace && entry.Enabled);
        Assert.False(entry.Direct);
        Assert.False(WorkerDefaults.IsEnabled("opencode", new CapatazOptions()));
        Assert.Contains("opencode", WorkerDefaults.KnownNames(options));
    }

    [Fact]
    public void AntigravityProfileDefaultsToTheAntigravityQuotaSourceAndAllowsOverride()
    {
        var options = new CapatazOptions
        {
            Antigravity =
            {
                Profiles =
                {
                    ["agy-a"] = new AntigravityProfileOptions { Model = "claude-sonnet-5-5-low" },
                    ["agy-b"] = new AntigravityProfileOptions { Model = "claude-sonnet-5-5-low", QuotaSource = "other" },
                },
            },
        };

        Assert.Equal("antigravity", WorkerDefaults.Resolve("agy-a", options).QuotaSource);
        Assert.Equal("other", WorkerDefaults.Resolve("agy-b", options).QuotaSource);
    }

    [Fact]
    public async Task WorkerWithTooSmallContextIsExcluded()
    {
        var result = await Catalog().EligibleAsync(All, false, CancellationToken.None, promptTokens: 500_000);

        Assert.Equal(["dsh", "claude"], result.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.ContextTooSmall)], result.Excluded);
    }

    [Fact]
    public async Task ContextFilterNeverEmptiesTheList()
    {
        var result = await Catalog().EligibleAsync(["codex"], false, CancellationToken.None, promptTokens: 5_000_000);

        Assert.Equal(["codex"], result.Eligible.Select(w => w.Name));
        Assert.Empty(result.Excluded);
    }

    [Fact]
    public async Task ContextFilterAlsoAppliesToTheLimitedFallback()
    {
        var catalog = Catalog(signals: new Signals(OverPace("codex"), OverPace("claude")));

        var result = await catalog.EligibleAsync(["codex", "claude"], false, CancellationToken.None, promptTokens: 500_000);

        Assert.Equal(["claude"], result.Eligible.Select(w => w.Name));
        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.ContextTooSmall)], result.Excluded);
    }

    [Fact]
    public async Task DisabledContextRoutingKeepsEveryone()
    {
        var options = new CapatazOptions { ContextRouting = new ContextRoutingOptions { Enabled = false } };

        var result = await Catalog(options).EligibleAsync(All, false, CancellationToken.None, promptTokens: 5_000_000);

        Assert.Equal(All, result.Eligible.Select(w => w.Name));
    }

    [Fact]
    public void AgyExecutableDoesNotInferAQuotaSource()
    {
        var options = new CapatazOptions
        {
            Workers =
            {
                ["antigravity"] = new WorkerEntryOptions
                {
                    QuotaScope = "Claude",
                    Command = new CommandWorkerOptions { Executable = "agy" },
                },
            },
        };
        var entry = Catalog(options).Get("antigravity");
        Assert.Null(entry.QuotaSource);
        Assert.Equal("Claude", entry.QuotaScope);
    }

    [Fact]
    public void AntigravityProfile_BecomesAnAcpWorkerOverAgyAcpWithTheProfileModel()
    {
        var options = new AntigravityOptions { Executable = "agy-custom", TimeoutSeconds = 120 };
        var profile = new AntigravityProfileOptions
            { Model = " gemini-3-pro ", CostRank = 40, CheapRepair = true, Description = "Gemini via ACP" };

        var acp = AntigravityAcp.ToAcpOptions(options, profile);
        var worker = new AcpWorker("agy-gemini", acp);

        Assert.Equal("agy-custom", acp.Executable);
        Assert.Equal(["acp"], acp.Arguments);
        Assert.Equal("gemini-3-pro", acp.Model);
        Assert.Equal(120, acp.TimeoutSeconds);
        Assert.Equal(40, acp.CostRank);
        Assert.True(acp.CheapRepair);
        Assert.Equal("agy-custom", worker.Executable);
        Assert.Equal("gemini-3-pro", worker.DefaultModel);

        var unset = AntigravityAcp.ToAcpOptions(options, new AntigravityProfileOptions());
        Assert.Null(unset.Model);
        Assert.Equal(50, unset.CostRank);
        Assert.False(unset.CheapRepair);
    }

    [Fact]
    public void AntigravityProfiles_ArePooledByDefault_GenericAcpWorkersAreNot()
    {
        // Issue #40 benchmark: the pool halved agy's time to first output with no failures.
        var options = new AntigravityOptions();
        var acp = AntigravityAcp.ToAcpOptions(options, new AntigravityProfileOptions());
        Assert.True(acp.Pooled);
        Assert.Equal(600, acp.IdleSeconds);

        options.Pooled = false;
        options.IdleSeconds = 30;
        var off = AntigravityAcp.ToAcpOptions(options, new AntigravityProfileOptions());
        Assert.False(off.Pooled);
        Assert.Equal(30, off.IdleSeconds);

        Assert.False(new AcpWorkerOptions().Pooled);
    }

    [Fact]
    public void AntigravityProfile_UsesItsCapabilityOverrides()
    {
        var options = new CapatazOptions();
        options.Antigravity.Profiles["agy-x"] = new AntigravityProfileOptions
            { CheapRepair = true, AnswersInPlace = true, MaxContextTokens = 200_000 };
        options.Antigravity.Profiles["agy-y"] = new AntigravityProfileOptions();

        var x = WorkerDefaults.Resolve("agy-x", options);
        Assert.True(x.CheapRepair);
        Assert.True(x.AnswersInPlace);
        Assert.Equal(200_000, x.MaxContextTokens);
        var y = WorkerDefaults.Resolve("agy-y", options);
        Assert.False(y.CheapRepair);
        Assert.False(y.AnswersInPlace);
        Assert.Null(y.MaxContextTokens);
    }

    [Fact]
    public void Resolve_InfersFamilyFromCommandModel()
    {
        var options = new CapatazOptions
        {
            Workers =
            {
                ["agy"] = new WorkerEntryOptions
                {
                    Command = new CommandWorkerOptions { Executable = "agy", Model = "claude-sonnet-5-5-low" },
                },
            },
        };
        Assert.Equal("anthropic", Catalog(options).Get("agy").ModelFamily);
    }

    [Fact]
    public void Resolve_AntigravityProfile_IsSyntheticSubscriptionEntry()
    {
        var options = new CapatazOptions
        {
            Antigravity =
            {
                Profiles =
                {
                    ["agy-sonnet"] = new AntigravityProfileOptions { Model = "claude-sonnet-5-5-low", QuotaScope = "Claude" },
                },
            },
        };
        var entry = WorkerDefaults.Resolve("agy-sonnet", options);
        Assert.Equal(WorkerBilling.Subscription, entry.Billing);
        Assert.Equal("antigravity", entry.QuotaSource);
        Assert.Equal("Claude", entry.QuotaScope);
        Assert.Equal("anthropic", entry.ModelFamily);
        Assert.Contains("agy-sonnet", WorkerDefaults.KnownNames(options));
    }

    [Fact]
    public async Task DisabledWorkerIsOmittedFromAllExcludedAsDisabledAndNeverComesBack()
    {
        var options = new CapatazOptions
        {
            Workers = { ["codex"] = new WorkerEntryOptions { Enabled = false } },
        };
        var catalog = Catalog(options, signals: new Signals(Quota("claude", 100)), budget: new Budget(money: true));

        Assert.DoesNotContain("codex", catalog.All.Select(w => w.Name));

        var result = await Eligible(catalog, ["codex", "dsh"]);
        Assert.Equal(["dsh"], result.Eligible.Select(w => w.Name));
        Assert.Contains(new WorkerExclusion("codex", WorkerExclusions.Disabled), result.Excluded);

        var single = await Eligible(catalog, ["codex"]);
        Assert.Empty(single.Eligible);
        Assert.Equal([new WorkerExclusion("codex", WorkerExclusions.Disabled)], single.Excluded);
    }

    [Fact]
    public void AntigravityProfileEnabledFlagAndWorkerOverride()
    {
        var options = new CapatazOptions
        {
            Antigravity =
            {
                Profiles =
                {
                    ["agy-sonnet"] = new AntigravityProfileOptions { Enabled = false, Model = "claude-sonnet-5-5-low" },
                    ["agy-gemini"] = new AntigravityProfileOptions { Enabled = false, Model = "gemini-4-hydrogen-medium" },
                },
            },
            Workers =
            {
                ["agy-gemini"] = new WorkerEntryOptions { Enabled = true },
            },
        };

        Assert.False(WorkerDefaults.IsEnabled("agy-sonnet", options));
        Assert.True(WorkerDefaults.IsEnabled("agy-gemini", options));
    }

    [Fact]
    public async Task EligibleAsyncDoesNotResurrectCircuitOpenWhenOthersAreQuotaExhausted()
    {
        var options = new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 1, CooldownSeconds = 300 },
        };
        var health = Build.WorkerHealthTracker(Options.Create(options));
        health.RecordFailure("dsh", "service unavailable");
        var registry = new WorkerRegistry([new Fake("dsh"), new Fake("codex")]);
        var signals = new Signals(new QuotaSignal("codex", 100, "7d", null, Paced: 100, UnderPace: false));
        var catalog = Build.WorkerCatalog(registry, Options.Create(options), signals, health: health);

        var result = await catalog.EligibleAsync(["dsh", "codex"], forceClaude: false, CancellationToken.None);

        Assert.Empty(result.Eligible);
        Assert.Contains(new WorkerExclusion("dsh", WorkerExclusions.CircuitOpen), result.Excluded);
        Assert.Contains(new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted), result.Excluded);
    }
}
