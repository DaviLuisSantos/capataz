using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Hardening of the signals the multidimensional router reads: held quota, quota circuits and peak pricing.</summary>
[Collection(TimingCollection.Name)]
public sealed class RoutingHardeningTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class StaticUsage(ClaudeUsageStatus? status) : IUsageSource
    {
        public ClaudeUsageStatus? Peek() => status;
    }

    private sealed class EmptyHistory : IWorkerHistory
    {
        public Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HistorySignal>>([]);
    }

    private sealed class Fake(string name) : IWorker
    {
        public string Name => name;

        public Task<WorkerResult> RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null) =>
            throw new NotSupportedException();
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
            Task.FromResult(new BudgetStatus("2026-12", 0, null, 0, 0, null, 0, null, money, claude));
    }

    private sealed class Source(params ArmObservation[] observations) : IArmStatsSource
    {
        public Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ArmObservation>>(observations);
    }

    // ---- (a) held quota in the signal ----

    [Fact]
    public async Task HeldQuotaEntersTheUsedPercentWithoutFittedWeights()
    {
        var options = new CapatazOptions();
        Assert.False(options.Budget.QuotaWeightsFitted);
        var status = new ClaudeUsageStatus([
            new ClaudeUsageWindow("session", null, 20, Now.AddHours(2), null, TimeSpan.FromHours(5)),
            new ClaudeUsageWindow("week", null, 10, Now.AddDays(3), null, TimeSpan.FromDays(7)),
        ], Now);
        var reservations = new QuotaReservations();
        reservations.Reserve(QuotaScopes.For(options, "claude"), "claude", 0m, new QuotaEstimate(10, 2));

        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["claude"] = new StaticUsage(status) },
            new EmptyHistory(), options, time: new FakeTime(Now), reservations: reservations);

        var signals = await provider.GetAsync("C:\\repo", CancellationToken.None);

        var claude = Assert.Single(signals.Quotas, q => q.Worker == "claude");
        Assert.Equal(30, claude.UsedPercent, 6);
        Assert.Equal(10, claude.HeldPoints!.Value, 6);
        Assert.Equal(0.6, claude.Elapsed!.Value, 6);
    }

    [Fact]
    public async Task WithoutReservationsTheSignalCarriesNoHeldPoints()
    {
        var status = new ClaudeUsageStatus([
            new ClaudeUsageWindow("session", null, 20, Now.AddHours(2), null, TimeSpan.FromHours(5)),
        ], Now);

        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["claude"] = new StaticUsage(status) },
            new EmptyHistory(), new CapatazOptions(), time: new FakeTime(Now));

        var signals = await provider.GetAsync("C:\\repo", CancellationToken.None);

        var claude = Assert.Single(signals.Quotas, q => q.Worker == "claude");
        Assert.Equal(20, claude.UsedPercent);
        Assert.Null(claude.HeldPoints);
    }

    // ---- (b) quota circuit with a long reset ----

    [Fact]
    public void QuotaCircuitWithResetFromTelemetryStaysOpenPastFiveHours()
    {
        var clock = new FakeTime(Now);
        var telemetry = new RateLimitTelemetry();
        telemetry.Report(new RateLimitSnapshot("claude", null, 100, null, Now.AddHours(123), Now));
        var health = Build.WorkerHealthTracker(
            Options.Create(new CapatazOptions { CircuitBreaker = new CircuitBreakerOptions { Enabled = true } }),
            clock, null, telemetry);

        health.RecordQuotaSignal("claude", new QuotaFailureSignal(FailureClass.QuotaExhausted, "weekly limit reached", null, null));

        Assert.False(health.IsAvailable("claude"));
        clock.Current = Now.AddHours(6);
        Assert.False(health.IsAvailable("claude"));
        clock.Current = Now.AddHours(100);
        Assert.False(health.IsAvailable("claude"));
        var until = health.GetStatus("claude").CircuitOpenUntil;
        Assert.NotNull(until);
        Assert.Equal(Now.AddHours(123), until.Value);
        clock.Current = Now.AddHours(124);
        Assert.True(health.IsAvailable("claude"));
    }

    [Fact]
    public void QuotaCircuitWithResetInTheReasonStaysOpenPastFiveHours()
    {
        var clock = new FakeTime(Now);
        var health = Build.WorkerHealthTracker(
            Options.Create(new CapatazOptions { CircuitBreaker = new CircuitBreakerOptions { Enabled = true } }), clock);

        health.RecordQuotaSignal("claude", new QuotaFailureSignal(
            FailureClass.QuotaExhausted, "weekly limit reached", null, Now.AddHours(123)));

        clock.Current = Now.AddHours(6);
        Assert.False(health.IsAvailable("claude"));
        clock.Current = Now.AddHours(124);
        Assert.True(health.IsAvailable("claude"));
    }

    // ---- WorkerCatalog: an open circuit never comes back ----

    [Fact]
    public async Task OpenCircuitDoesNotComeBackWhenEveryoneElseIsQuotaOrBudgetLimited()
    {
        var health = Build.WorkerHealthTracker(Options.Create(new CapatazOptions
        {
            CircuitBreaker = new CircuitBreakerOptions { Enabled = true, FailureThreshold = 1, CooldownSeconds = 300 },
        }));
        health.RecordFailure("dsh", "worker timed out");
        var catalog = Build.WorkerCatalog(
            new WorkerRegistry([new Fake("dsh"), new Fake("codex"), new Fake("claude")]),
            Options.Create(new CapatazOptions()),
            new Signals(new QuotaSignal("codex", 100, "week", null)),
            new Budget(claude: true),
            health: health);

        var result = await catalog.EligibleAsync(["dsh", "codex", "claude"], forceClaude: false, CancellationToken.None);

        // Only the budget-limited one comes back: neither the open circuit nor the spent quota does.
        Assert.Equal(["claude"], result.Eligible.Select(w => w.Name));
        Assert.Contains(new WorkerExclusion("dsh", WorkerExclusions.CircuitOpen), result.Excluded);
        Assert.Contains(new WorkerExclusion("codex", WorkerExclusions.QuotaExhausted), result.Excluded);
    }

    // ---- (c) peak multiplier only for dsh in the bandit ----

    private static WorkerEntry Worker(string name, WorkerBilling billing) =>
        new(name, name, billing, Shell: false, Network: false, Models: [], Efforts: [], CostRank: 10, QuotaSource: null,
            NeedsPlan: false, Direct: false, CheapRepair: false, AnswersInPlace: false);

    private static ArmObservation[] Paid(string worker, int count) =>
        [.. Enumerable.Range(0, count).Select(_ =>
            new ArmObservation(worker, worker, null, "change", "old", true, 0.5m, 1000, Now.AddDays(-1)))];

    private static Task<BanditTrace?> Suggest(string pairedWorker, DateTimeOffset at)
    {
        var source = new Source([.. Paid("codex", 40), .. Paid(pairedWorker, 40)]);
        return Build.BanditAdvisor(source, Options.Create(new CapatazOptions()), new FakeTime(at))
            .SuggestAsync([Worker("codex", WorkerBilling.Subscription), Worker(pairedWorker, WorkerBilling.Money)],
                RouteSignals.Empty, "old", "change", 42, false, new Random(7), CancellationToken.None);
    }

    [Fact]
    public async Task PeakWindowDoesNotChangeTheCostOfANonDshMoneyWorker()
    {
        var peak = new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero); // a Tuesday, 02:00 UTC
        Assert.True(PriceCalculator.IsPeak(new CapatazOptions().Dsh.Price, peak));
        var off = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        var atPeak = await Suggest("openrouter", peak);
        var offPeak = await Suggest("openrouter", off);

        Assert.Equal(offPeak!.Propensities["openrouter"], atPeak!.Propensities["openrouter"], 12);
    }

    [Fact]
    public async Task PeakWindowStillRaisesTheCostOfDsh()
    {
        var peak = new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);
        var off = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        var atPeak = await SuggestPaid(peak);
        var offPeak = await SuggestPaid(off);

        // Off peak both paid arms cost the same; at peak only dsh is repriced, so it loses share to openrouter.
        Assert.True(atPeak!.Propensities["dsh"] < offPeak!.Propensities["dsh"]);
    }

    private static Task<BanditTrace?> SuggestPaid(DateTimeOffset at)
    {
        var source = new Source([.. Paid("openrouter", 40), .. Paid("dsh", 40)]);
        return Build.BanditAdvisor(source, Options.Create(new CapatazOptions()), new FakeTime(at))
            .SuggestAsync([Worker("openrouter", WorkerBilling.Money), Worker("dsh", WorkerBilling.Money)],
                RouteSignals.Empty, "old", "change", 42, false, new Random(7), CancellationToken.None);
    }
}
