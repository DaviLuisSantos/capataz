using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class QuotaPaceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static ClaudeUsageWindow Session(double used, double hoursLeft) =>
        new("session", null, used, Now.AddHours(hoursLeft), null, TimeSpan.FromHours(5));

    private static ClaudeUsageWindow Week(double used, double daysLeft) =>
        new("week", null, used, Now.AddDays(daysLeft), null, TimeSpan.FromDays(7));

    private sealed class StaticUsage(params ClaudeUsageWindow[] windows) : IUsageSource
    {
        public ClaudeUsageStatus? Peek() => new(windows, Now);
    }

    private sealed class EmptyHistory : IWorkerHistory
    {
        public Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HistorySignal>>([]);
    }

    private static async Task<QuotaSignal> ClaudeSignalAsync(CapatazOptions options, params ClaudeUsageWindow[] windows)
    {
        var provider = Build.RouteSignalsProvider(
            new Dictionary<string, IUsageSource> { ["claude"] = new StaticUsage(windows) }, new EmptyHistory(), options,
            time: new ClaudeUsageTests.ManualTime(Now));
        return Assert.Single((await provider.GetAsync("", CancellationToken.None)).Quotas, q => q.Worker == "claude");
    }

    [Fact]
    public void Elapsed_is_the_share_of_the_window_gone()
    {
        Assert.Equal(0.8, QuotaPace.Elapsed(Session(0, hoursLeft: 1), Now), 6);
        Assert.Equal(0, QuotaPace.Elapsed(Session(0, hoursLeft: 5), Now), 6);
        Assert.Equal(0, QuotaPace.Elapsed(Session(0, hoursLeft: 9), Now), 6);
        // Unknown or stale: no slack is given.
        Assert.Equal(0, QuotaPace.Elapsed(Session(0, hoursLeft: -1), Now), 6);
        Assert.Equal(0, QuotaPace.Elapsed(new ClaudeUsageWindow("session", null, 0, null, null, TimeSpan.FromHours(5)), Now), 6);
        Assert.Equal(0, QuotaPace.Elapsed(new ClaudeUsageWindow("primary", null, 0, Now.AddHours(1), null), Now), 6);
    }

    [Fact]
    public void The_levels_rise_with_the_time_gone_up_to_the_ceiling()
    {
        // Avoid at 75, ceiling at 95: 20 points of slack at the reset.
        Assert.Equal(80, QuotaPace.PacedPercent(Session(80, hoursLeft: 5), Now, 75, 95), 6);
        Assert.Equal(70, QuotaPace.PacedPercent(Session(80, hoursLeft: 2.5), Now, 75, 95), 6);
        Assert.Equal(64, QuotaPace.PacedPercent(Session(80, hoursLeft: 1), Now, 75, 95), 6);
        // A ceiling below the avoid level gives no slack.
        Assert.Equal(80, QuotaPace.PacedPercent(Session(80, hoursLeft: 1), Now, 90, 70), 6);
    }

    [Fact]
    public void Under_pace_means_quota_would_be_left_at_the_reset()
    {
        Assert.True(QuotaPace.UnderPace(Session(20, hoursLeft: 1), Now));    // 80% gone, 20% used
        Assert.False(QuotaPace.UnderPace(Session(75, hoursLeft: 1), Now));   // within the margin of the pace line
        Assert.False(QuotaPace.UnderPace(Session(0, hoursLeft: 5), Now));    // just started
        Assert.False(QuotaPace.UnderPace(new ClaudeUsageWindow("session", null, 0, null, null), Now));
    }

    [Fact]
    public async Task The_signal_is_the_window_that_presses_most_for_its_pace()
    {
        var options = new CapatazOptions { Router = { AvoidAtPercent = 75 } };

        // The week is fuller, but it is nearly over; the session has just started.
        var signal = await ClaudeSignalAsync(options, Week(80, daysLeft: 0.7), Session(70, hoursLeft: 4.5));

        Assert.Equal(70, signal.UsedPercent);
        Assert.Equal(68, signal.PacedPercent, 6);
        Assert.False(signal.UnderPace);
    }

    [Fact]
    public async Task Without_pacing_the_signal_is_the_fullest_window()
    {
        var options = new CapatazOptions { Router = { AvoidAtPercent = 75, QuotaPacing = false } };

        var signal = await ClaudeSignalAsync(options, Week(80, daysLeft: 0.7), Session(70, hoursLeft: 4.5));

        Assert.Equal(80, signal.UsedPercent);
        Assert.Equal(80, signal.PacedPercent);
        Assert.False(signal.UnderPace);
    }

    [Fact]
    public async Task A_worker_is_under_pace_only_when_all_its_windows_are()
    {
        var options = new CapatazOptions();

        Assert.True((await ClaudeSignalAsync(options, Week(30, daysLeft: 1), Session(10, hoursLeft: 1))).UnderPace);
        Assert.False((await ClaudeSignalAsync(options, Week(84, daysLeft: 1), Session(10, hoursLeft: 1))).UnderPace);
    }

    [Fact]
    public async Task A_session_nobody_started_does_not_hide_an_idle_week()
    {
        var options = new CapatazOptions();

        // The provider reports an unused session as "resets five hours from now", whatever the time.
        Assert.True((await ClaudeSignalAsync(options, Week(30, daysLeft: 1), Session(0, hoursLeft: 5))).UnderPace);
        Assert.False((await ClaudeSignalAsync(options, Week(84, daysLeft: 1), Session(0, hoursLeft: 5))).UnderPace);
        Assert.False((await ClaudeSignalAsync(options, Week(0, daysLeft: 7), Session(0, hoursLeft: 5))).UnderPace);
    }

    private static WorkerEntry Entry(string name, WorkerBilling billing, int rank, string? quota) =>
        new(name, "", billing, false, false, [], [], rank, quota, false, false, false, false);

    [Theory]
    [InlineData(true, true, "codex")]    // idle subscription quota goes first
    [InlineData(true, false, "dsh")]     // not idle: the cheapest, as before
    [InlineData(false, true, "dsh")]     // preference switched off
    public void Idle_subscription_quota_is_used_before_a_paid_worker(bool prefer, bool underPace, string expected)
    {
        IReadOnlyList<WorkerEntry> workers =
            [Entry("dsh", WorkerBilling.Money, 10, null), Entry("codex", WorkerBilling.Subscription, 20, "codex")];
        var signals = new RouteSignals([new QuotaSignal("codex", 20, "primary", Now.AddHours(1), 4, underPace)], []);

        var suggestion = RuleAdvisor.Suggest(new AdvisorInput("fix the typo", null, workers, signals, PreferIdle: prefer));

        Assert.Equal(expected, suggestion.Worker);
    }
}
