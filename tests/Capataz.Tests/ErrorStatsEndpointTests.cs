using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Server;

namespace Capataz.Tests;

public class ErrorStatsEndpointTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Empty_store_returns_the_default_window_and_no_categories()
    {
        var stats = await StatsEndpoints.BuildErrorStatsAsync(new FakeEventStore(), Now, null);

        Assert.Equal(7, stats.Days);
        Assert.Equal(0, stats.Total);
        Assert.Empty(stats.Categories);
    }

    [Fact]
    public async Task Groups_two_categories_by_count_descending_and_uses_the_task_reason_for_needs_human()
    {
        var store = new FakeEventStore(
            JobFailedEvent(1, "a", Now.AddHours(-3), new JobFailed("worker_denied: acp worker requested permission", [], Category: FailureCategory.Permission)),
            JobFailedEvent(2, "b", Now.AddHours(-2), new JobFailed("worker_denied: acp worker requested permission", [], Category: FailureCategory.Permission)),
            JobFailedEvent(3, "c", Now.AddHours(-1), new JobFailed("stuck_loop", [], Category: FailureCategory.Loop)),
            JobFailedEvent(4, "d", Now.AddMinutes(-30), new JobFailed("needs_human", [], Category: FailureCategory.Other)),
            TaskFailedEvent(5, "d", "t1", Now.AddMinutes(-31), new TaskFailed("worker_denied: acp worker requested permission")));

        var stats = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7);

        Assert.Equal(7, stats.Days);
        Assert.Equal(4, stats.Total);
        Assert.Equal(["permission", "loop"], stats.Categories.Select(c => c.Category));
        Assert.Equal([3, 1], stats.Categories.Select(c => c.Count));
        var permission = stats.Categories[0];
        Assert.Equal("worker_denied: acp worker requested permission", permission.Examples[0].Reason);
        Assert.Equal("d", permission.Examples[0].JobId);
    }

    [Fact]
    public async Task Legacy_events_without_category_are_classified_from_reason_and_old_ones_are_excluded()
    {
        var store = new FakeEventStore(
            LegacyJobFailedEvent(1, "old", Now.AddDays(-10), "worker_denied: acp worker requested permission"),
            LegacyJobFailedEvent(2, "recent", Now.AddDays(-1), "stuck_loop"));

        var stats = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7);

        Assert.Equal(1, stats.Total);
        var category = Assert.Single(stats.Categories);
        Assert.Equal("loop", category.Category);
        Assert.Equal(1, category.Count);
        Assert.Equal("recent", Assert.Single(category.Examples).JobId);
    }

    private static TaskEvent JobFailedEvent(long id, string jobId, DateTimeOffset at, JobFailed payload) =>
        new(id, jobId, (int)id, JobEventTypes.JobFailed, at,
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), JobId: jobId);

    private static TaskEvent TaskFailedEvent(long id, string jobId, string taskId, DateTimeOffset at, TaskFailed payload) =>
        new(id, taskId, (int)id, EventTypes.TaskFailed, at,
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), JobId: jobId, SubtaskId: taskId);

    private static TaskEvent LegacyJobFailedEvent(long id, string jobId, DateTimeOffset at, string reason) =>
        new(id, jobId, (int)id, JobEventTypes.JobFailed, at,
            JsonSerializer.SerializeToElement(new { reason, completedSubtasks = Array.Empty<string>() }, CapatazJson.Options),
            JobId: jobId);

    private sealed class FakeEventStore(params TaskEvent[] events) : IEventStore
    {
        private readonly List<TaskEvent> _events = [.. events];

        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
            IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>(_events
                .Where(e => types.Contains(e.Type) && e.OccurredAt >= from && e.OccurredAt < to)
                .OrderBy(e => e.Id)
                .ToList());

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>(_events
                .Where(e => (e.JobId ?? e.TaskId) == jobId && e.Id > afterId)
                .OrderBy(e => e.Id)
                .ToList());

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>([]);

        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
