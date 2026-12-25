using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Streaming;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The repair ladder decided from the recent repairs: who credibly fails is not tried, the rest go by cost per working repair.</summary>
public sealed class RepairStatsTests : IAsyncLifetime
{
    private static readonly string[] All = ["dsh", "codex", "agy", "claude"];

    private readonly TempDir _data = new("capataz-repair-stats");
    private readonly CapatazOptions _options = new();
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

    private int _n;

    private async Task RepairsAsync(string worker, string trigger, int ok, int failed, decimal cost = 0, int rung = 1,
        string? failReason = "tests still fail")
    {
        for (var i = 0; i < ok + failed; i++)
        {
            var job = $"job{_n++}";
            var scope = new EventScope(job, null);
            await _store.AppendAsync(job, JobEventTypes.RepairStarted, new RepairStarted("subtask:A", rung, 1, worker, trigger), scope);
            await _store.AppendAsync(job, JobEventTypes.RepairFinished,
                new RepairFinished("subtask:A", rung, 1, i < ok, worker, null, cost, 1000, i < ok ? null : failReason), scope);
        }
    }

    private RepairStats Stats(TimeProvider? time = null) => new(_store, Options.Create(_options), time);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private async Task RepairsInRepoAsync(string repo, string worker, string trigger, int ok, int failed, string failReason = "tests still fail")
    {
        for (var i = 0; i < ok + failed; i++)
        {
            var job = $"job{_n++}";
            var scope = new EventScope(job, null);
            await _store.AppendAsync(job, JobEventTypes.JobCreated,
                new JobCreated(repo, "prompt", null, null, [worker], "main", "abc", false), scope);
            await _store.AppendAsync(job, JobEventTypes.RepairStarted, new RepairStarted("subtask:A", 1, 1, worker, trigger), scope);
            await _store.AppendAsync(job, JobEventTypes.RepairFinished,
                new RepairFinished("subtask:A", 1, 1, i < ok, worker, null, 0, 1000, i < ok ? null : failReason), scope);
        }
    }

    [Fact]
    public async Task A_repair_taken_off_the_branch_did_not_work()
    {
        var scope = new EventScope("j", null);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await _store.AppendAsync("j", JobEventTypes.RepairStarted, new RepairStarted("integration", 1, attempt, "dsh", "check_findings"), scope);
            await _store.AppendAsync("j", JobEventTypes.RepairFinished,
                new RepairFinished("integration", 1, attempt, true, "dsh", null, 0, 1000, null), scope);
        }
        await _store.AppendAsync("j", JobEventTypes.RepairUndone, new RepairUndone("c1", 1), scope);

        var arm = Assert.Single((await Stats().GetAsync(CancellationToken.None)).Arms);

        Assert.Equal((2, 1), (arm.Attempts, arm.Successes));
    }

    private ModelPolicy Policy()
    {
        var registry = new WorkerRegistry(All.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n })));
        return Build.ModelPolicy(_store, Options.Create(_options), null, Build.WorkerCatalog(registry, Options.Create(_options)), Stats());
    }

    private static PolicyRequest Repair(int rung, string worker, RepairKind kind, int attempt = 1) =>
        new(CallRole.Repair, "job", "A", attempt, rung, worker, null, null, All, false, RouteReasons.Repair, Kind: kind);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_history_is_summarized_by_worker_and_trigger()
    {
        await RepairsAsync("dsh", "test_failed", ok: 4, failed: 0, cost: 0.02m);
        await RepairsAsync("claude", "test_failed", ok: 0, failed: 6, cost: 0.09m, rung: 2);
        await RepairsAsync("codex", "test_failed", ok: 1, failed: 2, cost: 0.10m);
        // Says nothing about the worker: left out.
        await RepairsAsync("codex", "test_failed", ok: 0, failed: 3, failReason: "QUOTA (402): Insufficient Balance");
        await RepairsAsync("codex", "test_failed", ok: 0, failed: 1, failReason: "cancelled");
        // Said there was nothing to change: it fixed nothing.
        await _store.AppendAsync("said", JobEventTypes.RepairStarted, new RepairStarted("subtask:A", 1, 1, "codex", "test_failed"), new EventScope("said", null));
        await _store.AppendAsync("said", JobEventTypes.RepairFinished,
            new RepairFinished("subtask:A", 1, 1, true, "codex", null, 0, 1000, null, Said: "already done"), new EventScope("said", null));

        var history = await Stats().GetAsync(CancellationToken.None);

        var codex = history.Arms.Single(a => a.Worker == "codex");
        Assert.Equal((3, 1), (codex.Attempts, codex.Successes));
        Assert.Equal(0.30, codex.CostPerSuccessUsd!.Value, 6);
        var claude = history.Arms.Single(a => a.Worker == "claude");
        Assert.Equal((6, 0, 2), (claude.Attempts, claude.Successes, claude.Rung));
        Assert.Null(claude.CostPerSuccessUsd);

        Assert.True(history.CrediblyFails("claude", "test_failed"));
        Assert.False(history.CrediblyFails("claude", "no_changes"));
        Assert.False(history.CrediblyFails("codex", "test_failed")); // too few runs to say
        Assert.False(history.CrediblyFails("dsh", "test_failed"));
        Assert.True(history.Probability("dsh", "test_failed") > history.Probability("codex", "test_failed"));
        Assert.True(history.CostPerSuccess("dsh", "test_failed", 0.1) < history.CostPerSuccess("codex", "test_failed", 0.2));
    }

    [Theory]
    [InlineData("QUOTA (402): Insufficient Balance")]
    [InlineData("HTTP 429 too many requests")]
    [InlineData("HTTP 503 service unavailable")]
    [InlineData("context_length_exceeded: prompt is too long")]
    [InlineData("stuck_loop: no progress for 5 minutes")]
    [InlineData("max_steps: 50 steps")]
    [Trait("Category", "Slow")]
    public async Task Failures_that_say_nothing_about_the_worker_are_left_out(string reason)
    {
        await RepairsAsync("codex", "test_failed", ok: 0, failed: 5, failReason: reason);
        await RepairsAsync("codex", "test_failed", ok: 1, failed: 1);

        var history = await Stats().GetAsync(CancellationToken.None);

        var codex = history.Arms.Single(a => a.Worker == "codex");
        Assert.Equal((2, 1), (codex.Attempts, codex.Successes));
    }

    [Fact]
    public async Task Old_failures_weigh_less_than_recent_ones()
    {
        _options.Repair.HalfLifeDays = 7;
        _options.Repair.RetestAfterDays = 0;
        await RepairsAsync("codex", "test_failed", ok: 0, failed: 6);
        // 14 days later (two half-lives) the six failures weigh 1.5 runs in all.
        var later = new FixedTime(DateTimeOffset.UtcNow.AddDays(14));

        var aged = await Stats(later).GetAsync(CancellationToken.None);
        var fresh = await Stats().GetAsync(CancellationToken.None);

        var arm = aged.Arms.Single(a => a.Worker == "codex");
        Assert.Equal(6, arm.Attempts);
        Assert.Equal(1.5, arm.WAttempts, 1);
        Assert.False(aged.CrediblyFails("codex", "test_failed")); // weighs less than the runs needed
        Assert.True(fresh.CrediblyFails("codex", "test_failed"));
        Assert.True(aged.Probability("codex", "test_failed") > fresh.Probability("codex", "test_failed"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repository_has_its_own_arm_once_it_has_enough_runs()
    {
        _options.Repair.RetestAfterDays = 0;
        await RepairsInRepoAsync(@"C:\work\alpha", "codex", "test_failed", ok: 0, failed: 5);
        await RepairsInRepoAsync(@"C:\work\beta", "codex", "test_failed", ok: 5, failed: 0);
        await RepairsInRepoAsync(@"C:\work\gamma", "codex", "test_failed", ok: 0, failed: 1);

        var history = await Stats().GetAsync(CancellationToken.None);

        Assert.Single(history.Arms, a => a.Repo is null && a.Worker == "codex");
        Assert.Equal(3, history.Arms.Count(a => a.Repo is not null));
        // Globally it works half the time: nothing credible. In alpha it does not work, in beta it does.
        Assert.False(history.CrediblyFails("codex", "test_failed"));
        Assert.True(history.CrediblyFails("codex", "test_failed", @"C:\work\alpha"));
        Assert.False(history.CrediblyFails("codex", "test_failed", @"C:\work\beta"));
        Assert.True(history.Probability("codex", "test_failed", @"C:\work\beta") > history.Probability("codex", "test_failed", @"C:\work\alpha"));
        // gamma has one run only: the global arm answers.
        Assert.Equal(history.Probability("codex", "test_failed"), history.Probability("codex", "test_failed", @"C:\work\gamma"), 9);
    }

    [Fact]
    public async Task A_worker_that_credibly_fails_is_tried_again_after_the_retest_period()
    {
        _options.Repair.RetestAfterDays = 3;
        _options.Repair.HalfLifeDays = 0; // no decay: only the retest period changes the answer
        await RepairsAsync("claude", "test_failed", ok: 0, failed: 6, rung: 2);

        var soon = await Stats(new FixedTime(DateTimeOffset.UtcNow.AddDays(2))).GetAsync(CancellationToken.None);
        var late = await Stats(new FixedTime(DateTimeOffset.UtcNow.AddDays(4))).GetAsync(CancellationToken.None);

        Assert.True(soon.CrediblyFails("claude", "test_failed"));
        Assert.False(late.CrediblyFails("claude", "test_failed"));
        Assert.NotNull(late.Arms.Single().LastAt);
    }

    [Fact]
    public async Task Without_history_the_ladder_is_the_one_it_was()
    {
        var first = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);
        var second = await Policy().ChooseAsync(Repair(2, "claude", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.True(first.Proceed);
        Assert.Equal("dsh", first.Route.Worker);
        Assert.True(second.Proceed);
    }

    [Fact]
    public async Task A_worker_that_credibly_fails_gives_the_attempt_to_another()
    {
        await RepairsAsync("dsh", "build_failed", ok: 0, failed: 5);

        var choice = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.NotEqual("dsh", choice.Route.Worker);
        Assert.Equal(RouteReasons.CrossModelRepair, choice.Route.Reason);
        // Another trigger is another story.
        Assert.Equal("dsh", (await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.CriticFeedback), CancellationToken.None)).Route.Worker);
    }

    [Fact]
    public async Task The_other_worker_is_the_one_with_the_lowest_cost_per_working_repair()
    {
        // agy is cheaper per attempt but almost never works; codex costs more and works.
        await RepairsAsync("agy", "build_failed", ok: 1, failed: 2, cost: 0.05m);
        await RepairsAsync("codex", "build_failed", ok: 3, failed: 0, cost: 0.08m);

        var cross = await Policy().ChooseAsync(
            Repair(1, "dsh", RepairKind.SubtaskBuild, attempt: 2) with { ExcludedWorkers = ["dsh"] }, CancellationToken.None);

        Assert.Equal("codex", cross.Route.Worker);
    }

    [Fact]
    public async Task A_worker_that_works_clearly_more_often_takes_the_attempt_of_the_planned_one()
    {
        // dsh works one time in five: poor, but not enough to say it credibly fails.
        await RepairsAsync("dsh", "build_failed", ok: 1, failed: 4);
        await RepairsAsync("codex", "build_failed", ok: 5, failed: 0, cost: 0.001m);

        var choice = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.False((await Stats().GetAsync(CancellationToken.None)).CrediblyFails("dsh", "build_failed"));
        Assert.Equal("codex", choice.Route.Worker);
        Assert.Equal(RouteReasons.CrossModelRepair, choice.Route.Reason);
    }

    [Fact]
    public async Task A_small_sample_of_another_worker_does_not_replace_the_planned_one()
    {
        await RepairsAsync("dsh", "build_failed", ok: 1, failed: 4);
        await RepairsAsync("codex", "build_failed", ok: 3, failed: 0, cost: 0.001m);

        var choice = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.Equal("dsh", choice.Route.Worker);
    }

    [Fact]
    public async Task The_escalation_to_claude_is_never_cut_by_a_run_of_failures_in_the_history()
    {
        await RepairsAsync("claude", "test_failed", ok: 0, failed: 6, cost: 0.09m, rung: 2);
        var policy = Policy();

        var afterFailures = await policy.ChooseAsync(Repair(2, "claude", RepairKind.IntegrationTest), CancellationToken.None);
        var other = await policy.ChooseAsync(Repair(2, "claude", RepairKind.SubtaskNoChanges), CancellationToken.None);

        Assert.True(afterFailures.Proceed);
        Assert.Equal("claude", afterFailures.Route.Worker);
        Assert.True(other.Proceed);
    }

    [Fact]
    public async Task An_attempt_dearer_than_solving_by_hand_is_not_made()
    {
        await RepairsAsync("claude", "build_failed", ok: 1, failed: 2, cost: 0.60m, rung: 2);
        _options.Repair.HandCostUsd = 1;

        var stopped = await Policy().ChooseAsync(Repair(2, "claude", RepairKind.SubtaskBuild), CancellationToken.None);
        _options.Repair.HandCostUsd = 5;
        var allowed = await Policy().ChooseAsync(Repair(2, "claude", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.False(stopped.Proceed);
        Assert.Contains("by hand", stopped.StopReason);
        Assert.True(allowed.Proceed);
    }

    [Fact]
    public async Task Rung_1_is_skipped_when_escalating_at_once_is_worth_more()
    {
        // Too few runs for dsh to be judged as credibly failing; Claude repairs this almost always.
        await RepairsAsync("dsh", "build_failed", ok: 0, failed: 3, cost: 0.01m);
        await RepairsAsync("claude", "build_failed", ok: 5, failed: 0, cost: 0.05m, rung: 2);
        _options.Repair.HandCostUsd = 10;
        _options.Repair.DelayCostUsd = 0.5;
        _options.Repair.CrossModelRung1 = false;

        var choice = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.False(choice.Proceed);
        Assert.Contains("escalating is worth", choice.StopReason);
        var value = Assert.IsType<RepairValue>(choice.Value);
        Assert.True(value.SkipRung1);
        Assert.Equal(("dsh", 10d, 0.5), (value.Worker, value.ValueUsd, value.DelayUsd));
        // p1 = (0 + 2·(1/5)) / 5; p2 = (5 + 2·(6/7)) / 7.
        Assert.Equal(0.08, value.P1, 4);
        Assert.Equal(0.9592, value.P2, 4);
        Assert.Equal((0.01, 0.05), (value.C1, value.C2));
        Assert.Equal(value.P2 * 10 - 0.05, value.Escalate, 3);
        Assert.Equal(0.08 * 10 - 0.01 + 0.92 * (value.Escalate - 0.5), value.TryRung1, 3);
        Assert.True(value.Escalate > value.TryRung1);
        // When a wasted attempt costs little, trying the cheap worker first is worth more again.
        _options.Repair.DelayCostUsd = 0.02;
        Assert.True((await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None)).Proceed);
    }

    [Fact]
    public async Task A_cheap_attempt_worth_trying_goes_ahead_with_its_reckoning()
    {
        await RepairsAsync("dsh", "build_failed", ok: 3, failed: 1, cost: 0.01m);
        await RepairsAsync("claude", "build_failed", ok: 5, failed: 0, cost: 0.05m, rung: 2);
        _options.Repair.HandCostUsd = 10;

        var choice = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal("dsh", choice.Route.Worker);
        Assert.False(Assert.IsType<RepairValue>(choice.Value).SkipRung1);
    }

    [Fact]
    public async Task Without_a_value_for_a_fixed_task_there_is_no_reckoning()
    {
        await RepairsAsync("dsh", "build_failed", ok: 0, failed: 3, cost: 0.01m);
        await RepairsAsync("claude", "build_failed", ok: 5, failed: 0, cost: 0.05m, rung: 2);
        _options.Repair.DelayCostUsd = 0.5;

        var choice = await Policy().ChooseAsync(Repair(1, "dsh", RepairKind.SubtaskBuild), CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Null(choice.Value);
    }

    [Fact]
    public async Task Switched_off_the_history_changes_nothing()
    {
        await RepairsAsync("claude", "test_failed", ok: 0, failed: 6, rung: 2);
        _options.Repair.ByCostPerSuccess = false;

        Assert.True((await Policy().ChooseAsync(Repair(2, "claude", RepairKind.IntegrationTest), CancellationToken.None)).Proceed);
    }
}
