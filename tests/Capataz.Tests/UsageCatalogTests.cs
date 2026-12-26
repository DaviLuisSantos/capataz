using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Budget;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class UsageCatalogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSource : IUsageSource
    {
        public ClaudeUsageStatus? Status { get; set; }
        public Exception? Failure { get; set; }

        public ClaudeUsageStatus? Peek() => Failure is { } e ? throw e : Status;
    }

    private sealed class FakeWorkers : IWorkerCatalog
    {
        public List<WorkerEntry> Entries { get; } = [];
        public IReadOnlyList<WorkerEntry> All => Entries;
        public WorkerEntry Get(string name) => Entries.First(e => e.Name == name);
        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null) =>
            throw new NotSupportedException();
    }

    private sealed class FakeFreeQuota : IFreeQuotaTracker
    {
        public List<FreeQuotaSnapshot> Snapshots { get; } = [];
        public IReadOnlyList<FreeQuotaSnapshot> GetAllSnapshots() => Snapshots;
        public FreeQuotaGateResult CanAccept(string provider, string? model = null, long estimatedInputTokens = 0) => throw new NotSupportedException();
        public void RecordAttempt(string provider, string? model, long inputTokens, bool rateLimited, bool dailyExhausted, int? cooldownSeconds = null) => throw new NotSupportedException();
        public void SyncProviderDailyUsage(string provider, int usedRequestsToday, int? dailyLimit = null) => throw new NotSupportedException();
        public FreeQuotaSnapshot GetSnapshot(string provider, string? model = null) => throw new NotSupportedException();
    }

    private sealed class FakeBudget : IBudgetGuard
    {
        public BudgetStatus Status { get; set; } = Budget(0, null);
        public Exception? Failure { get; set; }

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Failure is { } e ? Task.FromException<BudgetStatus>(e) : Task.FromResult(Status);
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId, string? subtaskId, bool force, CancellationToken ct) => throw new NotSupportedException();
        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) => throw new NotSupportedException();
    }

    private static BudgetStatus Budget(decimal spent, decimal? limit, bool blocked = false, params ProviderSpend[] providers) =>
        new("2026-12", spent, limit, 0, 0, null, 0, null, blocked, false, MoneyByProvider: providers);

    private sealed class Rig
    {
        public CapatazOptions Options { get; } = new();
        public FakeWorkers Workers { get; } = new();
        public FakeSource Claude { get; } = new();
        public FakeSource Codex { get; } = new();
        public FakeSource Agy { get; } = new();
        public FakeFreeQuota FreeQuota { get; } = new();
        public FakeBudget Budget { get; } = new();
        public Dictionary<string, string> Environment { get; } = [];
        public Func<CancellationToken, Task<KeySpendDto?>> OpenRouterKey { get; set; } = _ => Task.FromResult<KeySpendDto?>(null);
        public Func<CancellationToken, Task<IReadOnlyList<UsageAmount>?>> DeepSeek { get; set; } = _ => Task.FromResult<IReadOnlyList<UsageAmount>?>(null);

        public Rig()
        {
            // The defaults cite codex (fallback lead and critic), which would make it active in every test.
            Options.Lead.Fallback = null;
            Options.Critic.Provider = "claude";
        }

        public void Worker(string name) => Workers.Entries.Add(WorkerDefaults.Resolve(name, Options));

        public void Profile(string name, string scope)
        {
            Options.Antigravity.Profiles[name] = new() { QuotaScope = scope, QuotaSource = "antigravity" };
            Worker(name);
        }

        public QuotaHistory? History { get; set; }

        public UsageCatalog Build() => Capataz.Tests.Support.Build.UsageCatalog(
            Options, Workers, Claude, Codex, Agy, FreeQuota, Budget,
            new UsageMeters(Options.Usage, Path.GetTempPath(), new FixedTime()),
            OpenRouterKey, DeepSeek, new FixedTime(), name => Environment.GetValueOrDefault(name), History);

        public Task<IReadOnlyList<UsageEntry>> GetAsync() => Build().GetAsync(CancellationToken.None);

        public async Task<UsageEntry> EntryAsync(string id) => (await GetAsync()).Single(e => e.Id == id);
    }

    private static ClaudeUsageStatus Status(params ClaudeUsageWindow[] windows) => new(windows, Now);

    private static async Task<UsageEntry> UntilAsync(UsageCatalog catalog, string id, Func<UsageEntry, bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var entry = (await catalog.GetAsync(CancellationToken.None)).Single(e => e.Id == id);
            if (done(entry))
                return entry;
            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task Entries_ComeInTheContractOrder()
    {
        var rig = new Rig();
        rig.Agy.Status = Status(
            new ClaudeUsageWindow("week", "Gemini", 10, null, null),
            new ClaudeUsageWindow("week", "Claude e GPT, versão", 20, null, null));
        rig.Options.Usage.Meters["Meu Plano"] = new UsageMeterOptions { Url = "not a url" };
        rig.Worker("dsh");
        rig.Budget.Status = Budget(3, 10, false, new ProviderSpend("dsh", 3, 2));

        var ids = (await rig.GetAsync()).Select(e => e.Id).ToList();

        Assert.Equal(
            ["claude", "codex", "agy-gemini", "agy-claude-e-gpt-versao", "gemini", "openrouter", "opencode", "deepseek", "anthropic", "meter-meu-plano", "money", "money-deepseek"],
            ids);
        Assert.All(ids, id => Assert.Matches("^[a-z0-9-]+$", id));
    }

    [Fact]
    public async Task Codex_DisabledAndNotCited_IsInactive()
    {
        var rig = new Rig();

        var codex = await rig.EntryAsync("codex");

        Assert.False(codex.Active);
        Assert.Empty(codex.Workers);
        Assert.True(codex.Checking);
    }

    [Fact]
    public async Task OpenCode_InactiveWhenDisabledOrWithoutOpenCodeFreeModels()
    {
        var rig = new Rig();
        rig.Options.OpenCode.Enabled = false;
        rig.Options.OpenCode.Models = ["opencode/big-pickle"];
        Assert.False((await rig.EntryAsync("opencode")).Active);

        rig.Options.OpenCode.Enabled = true;
        rig.Options.OpenCode.Models = ["openrouter/nvidia/nemotron-3-ultra-550b-a55b:free"];
        var openRouterOnly = await rig.EntryAsync("opencode");
        Assert.False(openRouterOnly.Active);
        Assert.Empty(openRouterOnly.Windows);
    }

    [Fact]
    public async Task OpenCode_ShowsAvailableFreeModelsAndCallsToday()
    {
        var rig = new Rig();
        rig.Options.OpenCode.Enabled = true;
        rig.Options.OpenCode.Models =
        [
            "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free",
            "opencode/deepseek-v4.1-flash-free",
            "opencode/big-pickle",
            "opencode/nemotron-3.5-lightning-free",
        ];

        var fresh = await rig.EntryAsync("opencode");
        Assert.True(fresh.Active);
        var wFresh = Assert.Single(fresh.Windows);
        Assert.Equal(0, wFresh.UsedPercent);
        Assert.Equal("3 de 3 modelos livres · 0 chamadas", wFresh.Detail);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero), wFresh.ResetsAt);
        Assert.Null(fresh.Note);

        var reset = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        rig.FreeQuota.Snapshots.Add(new FreeQuotaSnapshot("opencode", null, 5, null, 0, null, 0, null, 0, false, null, reset));
        rig.FreeQuota.Snapshots.Add(new FreeQuotaSnapshot("opencode", "opencode/big-pickle", 5, null, 0, null, 0, null, 0, true, reset, reset));

        var partial = await rig.EntryAsync("opencode");
        var wPartial = Assert.Single(partial.Windows);
        Assert.InRange(wPartial.UsedPercent, 33.3, 33.4);
        Assert.Equal("2 de 3 modelos livres · 5 chamadas", wPartial.Detail);
        Assert.Equal("Esgotados hoje: big-pickle", partial.Note);

        rig.FreeQuota.Snapshots.Clear();
        rig.FreeQuota.Snapshots.Add(new FreeQuotaSnapshot("opencode", null, 12, null, 0, null, 0, null, 0, true, reset, reset));
        var exhausted = await rig.EntryAsync("opencode");
        var wExhausted = Assert.Single(exhausted.Windows);
        Assert.Equal(100, wExhausted.UsedPercent);
        Assert.Equal("0 de 3 modelos livres · 12 chamadas", wExhausted.Detail);
    }

    [Theory]
    [InlineData("lead")]
    [InlineData("fallback")]
    [InlineData("escalation")]
    [InlineData("critic")]
    public async Task Codex_CitedAsProvider_IsActive(string where)
    {
        var rig = new Rig();
        switch (where)
        {
            case "lead": rig.Options.Lead.Provider = "codex"; break;
            case "fallback": rig.Options.Lead.Fallback = "codex"; break;
            case "escalation": rig.Options.Lead.EscalationProvider = "codex"; break;
            default: rig.Options.Critic.Provider = "codex"; break;
        }

        Assert.True((await rig.EntryAsync("codex")).Active);
    }

    [Fact]
    public async Task Codex_EnabledWorker_IsActiveAndListed()
    {
        var rig = new Rig();
        rig.Worker("codex");

        var codex = await rig.EntryAsync("codex");

        Assert.True(codex.Active);
        Assert.Equal(["codex"], codex.Workers);
    }

    [Fact]
    public async Task Codex_WindowsUseTheDurationLabel_SecondaryFirst()
    {
        var rig = new Rig();
        rig.Codex.Status = Status(
            new ClaudeUsageWindow("primary", null, 30, Now.AddHours(1), "5 horas"),
            new ClaudeUsageWindow("secondary", null, 60, Now.AddDays(3), "7 dias"));

        var codex = await rig.EntryAsync("codex");
        Assert.Equal(["7 dias", "5 horas"], codex.Windows.Select(w => w.Label));

        rig.Codex.Status = Status(
            new ClaudeUsageWindow("primary", null, 30, null, null),
            new ClaudeUsageWindow("secondary", null, 60, null, null));
        Assert.Equal(["Secundária", "Principal"], (await rig.EntryAsync("codex")).Windows.Select(w => w.Label));
    }

    [Fact]
    public async Task Claude_LoginRequired_BringsTheLoginCommand()
    {
        var rig = new Rig();
        rig.Claude.Status = Status();
        Assert.Null((await rig.EntryAsync("claude")).LoginCommand);

        rig.Claude.Status = Status() with { LoginRequired = true };
        Assert.Equal("claude auth login", (await rig.EntryAsync("claude")).LoginCommand);
    }

    [Fact]
    public async Task Claude_WindowsAreLongestFirst_WithScopedOnesOffTheRings()
    {
        var rig = new Rig();
        rig.Claude.Status = Status(
            new ClaudeUsageWindow("session", null, 12, null, "4pm"),
            new ClaudeUsageWindow("week", "Opus", 80, Now.AddDays(2), "Dec 18"),
            new ClaudeUsageWindow("week", null, 40, Now.AddDays(2), "Dec 18"));

        var claude = await rig.EntryAsync("claude");

        Assert.Equal(
            [
                new UsageWindow("Semana", 40, Now.AddDays(2)),
                new UsageWindow("Semana (Opus)", 80, Now.AddDays(2), Ring: false),
                new UsageWindow("5 horas", 12, null, "4pm"),
            ],
            claude.Windows);
        Assert.False(claude.Checking);
        Assert.Equal(Now, claude.FetchedAt);
        Assert.True(claude.Active);
        Assert.Equal("subscription", claude.Kind);
    }

    [Fact]
    public async Task Antigravity_HasOneEntryPerScope_WithItsWorkers()
    {
        var rig = new Rig();
        rig.Profile("agy-flash", "Gemini");
        rig.Agy.Status = Status(
            new ClaudeUsageWindow("session", "Gemini", 10, Now.AddHours(1), null),
            new ClaudeUsageWindow("week", "Gemini", 20, Now.AddDays(1), null),
            new ClaudeUsageWindow("week", "Claude and GPT", 30, Now.AddDays(1), null));

        var entries = await rig.GetAsync();

        var gemini = entries.Single(e => e.Id == "agy-gemini");
        Assert.Equal("Antigravity · Gemini", gemini.Name);
        Assert.Equal("agy Gem", gemini.Short);
        Assert.Equal("gemini", gemini.Mark);
        Assert.Equal(["Semana", "5 horas"], gemini.Windows.Select(w => w.Label));
        Assert.True(gemini.Active);
        Assert.Equal(["agy-flash"], gemini.Workers);

        var other = entries.Single(e => e.Id == "agy-claude-and-gpt");
        Assert.Equal("agy 3P", other.Short);
        Assert.Equal("thirdparty", other.Mark);
        Assert.False(other.Active);
        Assert.Empty(other.Workers);
    }

    [Fact]
    public async Task Antigravity_WorkerScopeThatMatchesNothing_BelongsToEveryScope()
    {
        var rig = new Rig();
        rig.Profile("agy-odd", "Mistral");
        rig.Agy.Status = Status(
            new ClaudeUsageWindow("week", "Gemini", 20, null, null),
            new ClaudeUsageWindow("week", "Claude and GPT", 30, null, null));

        var agy = (await rig.GetAsync()).Where(e => e.Id.StartsWith("agy-", StringComparison.Ordinal)).ToList();

        Assert.Equal(2, agy.Count);
        Assert.All(agy, e => Assert.Equal(["agy-odd"], e.Workers));
    }

    [Fact]
    public async Task Antigravity_WithoutWindows_AppearsOnlyWithAnError()
    {
        var rig = new Rig();
        rig.Agy.Status = Status();
        Assert.DoesNotContain(await rig.GetAsync(), e => e.Id.StartsWith("agy", StringComparison.Ordinal));

        rig.Agy.Status = new ClaudeUsageStatus([], Now, "O agy não informou os limites.");
        var agy = await rig.EntryAsync("agy");
        Assert.Equal("O agy não informou os limites.", agy.Error);
        Assert.Equal("Antigravity", agy.Name);
    }

    [Fact]
    public async Task Gemini_WithAProviderLimit_HasOneWindowForToday()
    {
        var rig = new Rig();
        rig.FreeQuota.Snapshots.Add(Snapshot("gemini", null, 12, 50));
        rig.FreeQuota.Snapshots.Add(Snapshot("gemini", "flash", 9, 20));

        var gemini = await rig.EntryAsync("gemini");

        Assert.Equal([new UsageWindow("Hoje", 24, Now.AddHours(8), "12 de 50 pedidos")], gemini.Windows);
    }

    [Fact]
    public async Task Gemini_WithoutAProviderLimit_HasOneWindowPerLimitedModel_MostUsedFirst()
    {
        var rig = new Rig();
        rig.FreeQuota.Snapshots.Add(Snapshot("gemini", null, 30, null));
        rig.FreeQuota.Snapshots.Add(Snapshot("gemini", "flash", 5, 20));
        rig.FreeQuota.Snapshots.Add(Snapshot("gemini", "lite", 4, 1000, exhausted: true));
        rig.FreeQuota.Snapshots.Add(Snapshot("gemini", "unlimited", 21, null));

        var gemini = await rig.EntryAsync("gemini");

        Assert.Equal(["Hoje (lite)", "Hoje (flash)"], gemini.Windows.Select(w => w.Label));
        Assert.Equal(100, gemini.Windows[0].UsedPercent);
        Assert.Equal("4 de 1.000 pedidos", gemini.Windows[0].Detail);
    }

    [Fact]
    public async Task Gemini_IsActiveOnlyWhenEnabledFreeAndWithAKey()
    {
        var rig = new Rig();
        rig.Options.Gemini.Enabled = true;
        rig.Options.Gemini.FreeTierOnly = true;
        Assert.False((await rig.EntryAsync("gemini")).Active);

        rig.Environment[rig.Options.Gemini.ApiKeyVariable] = "key";
        Assert.True((await rig.EntryAsync("gemini")).Active);

        rig.Options.Gemini.FreeTierOnly = false;
        Assert.False((await rig.EntryAsync("gemini")).Active);
    }

    [Fact]
    public async Task OpenRouter_AddsTheKeyLimitOnceItIsRead()
    {
        var rig = new Rig();
        rig.Options.OpenRouter.Enabled = true;
        rig.Environment[rig.Options.OpenRouter.ApiKeyVariable] = "key";
        rig.FreeQuota.Snapshots.Add(Snapshot("openrouter", null, 10, 1000));
        rig.OpenRouterKey = _ => Task.FromResult<KeySpendDto?>(
            new KeySpendDto("openrouter", "hash", 2.5m, null, null, null, 10m, 7.5m, 0m));

        var entry = await UntilAsync(rig.Build(), "openrouter", e => e.Windows.Count == 2);

        Assert.True(entry.Active);
        Assert.Equal(new UsageWindow("Limite da chave", 25, null, "US$ 2,50 de US$ 10,00"), entry.Windows[0]);
        Assert.Equal("Hoje", entry.Windows[1].Label);
    }

    [Fact]
    public async Task DeepSeek_ShowsTheLargestBalance_AndTheRestInTheBreakdown()
    {
        var rig = new Rig();
        rig.Worker("dsh");
        rig.Environment[rig.Options.Dsh.ApiKeyVariable] = "key";
        rig.DeepSeek = _ => Task.FromResult<IReadOnlyList<UsageAmount>?>(
            [new UsageAmount("Saldo", 3m, "CNY"), new UsageAmount("Saldo", 12m, "USD")]);

        var entry = await UntilAsync(rig.Build(), "deepseek", e => !e.Checking);

        Assert.True(entry.Active);
        Assert.Equal(new UsageAmount("Saldo", 12m, "USD"), entry.Balance);
        Assert.Equal([new UsageAmount("Saldo", 3m, "CNY")], entry.Breakdown);
        Assert.Equal(["dsh"], entry.Workers);
    }

    [Fact]
    public async Task DeepSeek_WithoutAKey_IsInactiveAndReadsNothing()
    {
        var rig = new Rig();
        rig.Worker("dsh");
        rig.DeepSeek = _ => throw new InvalidOperationException("must not be called");

        var entry = await rig.EntryAsync("deepseek");

        Assert.False(entry.Active);
        Assert.False(entry.Checking);
        Assert.Null(entry.Error);
    }

    [Fact]
    public async Task DeepSeek_AReadThatThrows_GivesAnErrorWithoutItsMessage()
    {
        var rig = new Rig();
        rig.Environment[rig.Options.Dsh.ApiKeyVariable] = "sk-very-secret";
        rig.DeepSeek = _ => throw new InvalidOperationException("sk-very-secret at https://api.example");

        var entry = await UntilAsync(rig.Build(), "deepseek", e => !e.Checking);

        Assert.Equal("Não foi possível ler o saldo do DeepSeek.", entry.Error);
        Assert.Null(entry.Balance);
    }

    [Fact]
    public async Task Money_WithALimit_HasTheMonthWindow()
    {
        var rig = new Rig();
        rig.Worker("dsh");
        rig.Worker("gemini");
        rig.Budget.Status = Budget(12.5m, 50m, false,
            new ProviderSpend("dsh", 10m, 3), new ProviderSpend("google", 2.5m, 1));

        var entries = await rig.GetAsync();

        var total = entries.Single(e => e.Id == "money");
        Assert.True(total.Active);
        Assert.False(total.Blocked);
        Assert.Equal([new UsageWindow("Orçamento do mês", 25, null, "US$ 12,50 de US$ 50,00")], total.Windows);
        Assert.Equal([new UsageAmount("DeepSeek", 10m, "USD", 3), new UsageAmount("Gemini", 2.5m, "USD", 1)], total.Breakdown);
        Assert.Equal(["dsh", "gemini"], total.Workers);

        var deepseek = entries.Single(e => e.Id == "money-deepseek");
        Assert.True(deepseek.StatsOnly);
        Assert.Equal("DeepSeek (pago por uso)", deepseek.Name);
        Assert.Equal("US$ 10,00 de US$ 50,00 · 3 chamadas", deepseek.Windows.Single().Detail);
        Assert.Equal(["dsh"], deepseek.Workers);

        var gemini = entries.Single(e => e.Id == "money-gemini");
        Assert.Equal("US$ 2,50 de US$ 50,00 · 1 chamada", gemini.Windows.Single().Detail);
        Assert.Equal(["gemini"], gemini.Workers);
    }

    [Fact]
    public async Task Money_WithoutALimit_ShowsWhatWasSpent()
    {
        var rig = new Rig();
        rig.Budget.Status = Budget(1234.5m, null, false, new ProviderSpend("dsh", 1234.5m, 7));

        var entries = await rig.GetAsync();

        var total = entries.Single(e => e.Id == "money");
        Assert.Empty(total.Windows);
        Assert.Equal(new UsageAmount("Gasto no mês", 1234.5m, "USD"), total.Balance);
        Assert.Equal("US$ 1.234,50 gastos no mês, sem limite definido.", total.Note);

        var provider = entries.Single(e => e.Id == "money-deepseek");
        Assert.Equal(new UsageAmount("Gasto no mês", 1234.5m, "USD", 7), provider.Balance);
        Assert.Equal("US$ 1.234,50 gastos no mês (7 chamadas), sem limite definido.", provider.Note);
    }

    [Fact]
    public async Task Money_Blocked_SaysSo()
    {
        var rig = new Rig();
        rig.Budget.Status = Budget(50m, 50m, true, new ProviderSpend("dsh", 50m, 9));

        var entries = await rig.GetAsync();

        var total = entries.Single(e => e.Id == "money");
        Assert.True(total.Blocked);
        Assert.Equal("US$ 50,00 de US$ 50,00 · bloqueado", total.Windows.Single().Detail);
        Assert.True(entries.Single(e => e.Id == "money-deepseek").Blocked);
    }

    [Fact]
    public async Task Money_WithoutPaidWorkersOrSpending_DoesNotExist()
    {
        var rig = new Rig();
        rig.Worker("codex");

        Assert.DoesNotContain(await rig.GetAsync(), e => e.Kind == "money");
    }

    [Fact]
    public async Task ASourceThatThrows_DoesNotTakeTheListDown()
    {
        var rig = new Rig();
        rig.Worker("dsh");
        rig.Claude.Failure = new InvalidOperationException("boom");
        rig.Agy.Failure = new InvalidOperationException("boom");
        rig.Budget.Failure = new InvalidOperationException("boom");

        var entries = await rig.GetAsync();

        Assert.Equal(["claude", "codex", "agy", "gemini", "openrouter", "opencode", "deepseek", "anthropic", "money"], entries.Select(e => e.Id));
        Assert.All(entries.Where(e => e.Id is "claude" or "agy" or "money"), e => Assert.NotNull(e.Error));
        Assert.DoesNotContain(entries, e => e.Error?.Contains("boom", StringComparison.Ordinal) == true);
    }

    private static QuotaEventStore WeeklyHistory()
    {
        var store = new QuotaEventStore();
        for (var back = 1; back <= 2; back++)
        {
            var reset = Now.AddDays(2 - 7 * back);
            store.Add("claude", reset.AddDays(-2), new QuotaWindowRead("week", null, back * 10, reset));
        }
        return store;
    }

    [Fact]
    public async Task NormalPercent_IsComputedInTheBackground_WithoutHoldingTheList()
    {
        var release = new TaskCompletionSource();
        var store = WeeklyHistory();
        store.Hold = release.Task;
        var rig = new Rig { History = new QuotaHistory(store, new FixedTime()) };
        rig.Claude.Status = Status(new ClaudeUsageWindow("week", null, 40, Now.AddDays(2), "Dec 18"));
        var catalog = rig.Build();

        var first = (await catalog.GetAsync(CancellationToken.None)).Single(e => e.Id == "claude");
        Assert.Null(first.Windows.Single().NormalPercent);

        release.SetResult();
        var later = await UntilAsync(catalog, "claude", e => e.Windows.Single().NormalPercent is not null);
        Assert.Equal(15, later.Windows.Single().NormalPercent);
    }

    [Fact]
    public async Task NormalPercent_DatabaseFailure_LeavesTheListIntact()
    {
        var store = WeeklyHistory();
        store.Failure = new InvalidOperationException("boom");
        var rig = new Rig { History = new QuotaHistory(store, new FixedTime()) };
        rig.Claude.Status = Status(new ClaudeUsageWindow("week", null, 40, Now.AddDays(2), "Dec 18"));
        var catalog = rig.Build();

        await catalog.GetAsync(CancellationToken.None);
        await Task.Delay(100);
        var claude = (await catalog.GetAsync(CancellationToken.None)).Single(e => e.Id == "claude");

        Assert.Equal(40, claude.Windows.Single().UsedPercent);
        Assert.Null(claude.Windows.Single().NormalPercent);
        Assert.Null(claude.Error);
    }

    private static FreeQuotaSnapshot Snapshot(string provider, string? model, int used, int? limit, bool exhausted = false) =>
        new(provider, model, used, limit, 0, null, 0, null,
            limit is { } l ? Math.Min(100.0, used * 100.0 / l) : 0, exhausted, null, Now.AddHours(8));
}
