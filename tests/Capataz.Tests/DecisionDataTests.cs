using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;

namespace Capataz.Tests;

/// <summary>The data the selectors learn from: arm fallback, throwaway repositories, thresholds and the quota log.</summary>
public sealed class DecisionDataTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static ArmObservation Obs(string arm, bool success, string repo = "r1", decimal? cost = null)
    {
        var (worker, model) = ArmIds.Parse(arm);
        return new ArmObservation(arm, worker, model, "change", repo, success, cost, 2000, Now);
    }

    [Fact]
    public void A_model_arm_without_runs_reads_the_runs_of_its_worker()
    {
        var stats = ScopedArmStats.Build([Obs("dsh", true, cost: 0.2m), Obs("dsh", true), Obs("dsh", false)], Now, 21);

        Assert.Equal((2, 1), stats.Get("dsh:deepseek-flash", "global"));
        Assert.Equal((2, 1), stats.Get("dsh:deepseek-flash", "repo:r1|kind:change"));
        Assert.Equal(0.2, stats.MeanCostUsd("dsh:deepseek-flash"), 6);
        Assert.Equal(2, stats.MeanDurationSec("dsh:deepseek-flash"), 6);
    }

    [Fact]
    public void A_model_arm_with_runs_of_its_own_does_not_read_the_worker()
    {
        var stats = ScopedArmStats.Build([Obs("dsh", true), Obs("dsh", true), Obs("dsh:deepseek-flash", false)], Now, 21);

        Assert.Equal((0, 1), stats.Get("dsh:deepseek-flash", "global"));
        Assert.Equal((0, 0), stats.Get("codex:gpt", "global"));
    }

    [Fact]
    public void A_throwaway_repository_counts_only_for_itself()
    {
        var temp = ArmStatistics.RepoKey(Path.Combine(Path.GetTempPath(), "capataz-bench-x"));
        Assert.True(ArmStatistics.IsTempRepo(temp));
        Assert.False(ArmStatistics.IsTempRepo("r1"));
        Assert.False(ArmStatistics.IsTempRepo(ArmStatistics.RepoKey(Path.GetTempPath())));

        var stats = ScopedArmStats.Build([Obs("dsh", true), Obs("dsh", false, repo: temp)], Now, 21);

        Assert.Equal((1, 0), stats.Get("dsh", "global"));
        Assert.Equal((1, 0), stats.Get("dsh", "kind:change"));
        Assert.Equal((0, 1), stats.Get("dsh", $"repo:{temp}|kind:change"));
    }

    [Theory]
    [InlineData(75, 90, 75)]
    [InlineData(75, 75, 60)]
    [InlineData(95, 75, 60)]
    [InlineData(50, 10, 0)]
    public void The_warn_level_always_stays_below_the_avoid_level(double warn, double avoid, double expected)
    {
        var router = new RouterOptions { WarnAtPercent = warn, AvoidAtPercent = avoid };

        Assert.Equal(expected, router.EffectiveWarnAtPercent);
    }

    [Fact]
    public async Task The_quota_log_writes_each_reading_once()
    {
        var store = new RecordingStore();
        var log = new QuotaLog(store);
        var reading = new ClaudeUsageStatus(
            [new ClaudeUsageWindow("5h", null, 42, Now.AddHours(3), null), new ClaudeUsageWindow("7d", "opus", 10, null, null)], Now);

        await log.RecordAsync("claude", reading);
        await log.RecordAsync("claude", reading);
        await log.RecordAsync("claude", reading with { FetchedAt = Now.AddMinutes(2) });
        await log.RecordAsync("codex", null);
        await log.RecordAsync("codex", new ClaudeUsageStatus([], Now));
        await log.RecordAsync("codex", reading with { Error = "boom" });

        Assert.Equal(2, store.Appended.Count);
        var (stream, type, payload) = store.Appended[0];
        Assert.Equal(QuotaLog.StreamId, stream);
        Assert.Equal(EventTypes.QuotaRead, type);
        var read = Assert.IsType<QuotaRead>(payload);
        Assert.Equal("claude", read.Source);
        Assert.Equal(Now, read.FetchedAt);
        Assert.Equal([new QuotaWindowRead("5h", null, 42, Now.AddHours(3)), new QuotaWindowRead("7d", "opus", 10, null)], read.Windows);
    }

    private sealed class RecordingStore : IEventStore
    {
        public List<(string Stream, string Type, object? Payload)> Appended { get; } = [];

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default)
        {
            Appended.Add((taskId, type, payload));
            return Task.FromResult(new TaskEvent(Appended.Count, taskId, Appended.Count, type, Now, default));
        }

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            AppendAsync(streamId, type, payload, ct);

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>([]);

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>([]);

        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>([]);
    }
}
