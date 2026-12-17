using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Server;

namespace Capataz.Tests;

public class ErrorStatsFilterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Dedupe_multiple_job_failed_events_per_job_keeps_newest_only()
    {
        var store = new FakeEventStore(
            JobFailedEvent(1, "job1", Now.AddHours(-3), new JobFailed("first failure", [], Category: FailureCategory.Infra)),
            JobFailedEvent(2, "job1", Now.AddHours(-2), new JobFailed("second failure", [], Category: FailureCategory.Permission)),
            JobFailedEvent(3, "job1", Now.AddHours(-1), new JobFailed("third failure", [], Category: FailureCategory.Quota)),
            JobFailedEvent(4, "job2", Now.AddMinutes(-30), new JobFailed("stuck_loop", [], Category: FailureCategory.Loop)));

        var stats = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7);

        Assert.Equal(2, stats.Total);
        var categories = stats.Categories.Select(c => c.Category).ToList();
        Assert.Contains("quota", categories);
        Assert.Contains("loop", categories);
        var quotaCat = stats.Categories.First(c => c.Category == "quota");
        Assert.Single(quotaCat.Examples);
        Assert.Equal("job1", quotaCat.Examples[0].JobId);
        Assert.Equal("third failure", quotaCat.Examples[0].Reason);
    }

    [Fact]
    public async Task Origin_filter_matches_job_origin_channel_case_insensitive()
    {
        var job1Created = JobCreatedEvent(1, "job1", Now.AddHours(-3), "ui");
        var job1Failed = JobFailedEvent(2, "job1", Now.AddHours(-3), new JobFailed("ui failure", [], Category: FailureCategory.Infra));
        var job2Created = JobCreatedEvent(3, "job2", Now.AddHours(-2), "CLI");
        var job2Failed = JobFailedEvent(4, "job2", Now.AddHours(-2), new JobFailed("cli failure", [], Category: FailureCategory.Permission));
        var job3Created = JobCreatedEvent(5, "job3", Now.AddHours(-1), "mcp");
        var job3Failed = JobFailedEvent(6, "job3", Now.AddHours(-1), new JobFailed("mcp failure", [], Category: FailureCategory.Quota));
        var job4Created = JobCreatedEvent(7, "job4", Now.AddMinutes(-30), "api");
        var job4Failed = JobFailedEvent(8, "job4", Now.AddMinutes(-30), new JobFailed("api failure", [], Category: FailureCategory.Loop));

        var store = new FakeEventStore(job1Created, job1Failed, job2Created, job2Failed, job3Created, job3Failed, job4Created, job4Failed);

        var statsUi = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, null, "ui");
        Assert.Equal(1, statsUi.Total);
        Assert.Equal("ui failure", statsUi.Categories[0].Examples[0].Reason);

        var statsCli = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, null, "CLI");
        Assert.Equal(1, statsCli.Total);
        Assert.Equal("cli failure", statsCli.Categories[0].Examples[0].Reason);

        var statsMcp = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, null, "MCP");
        Assert.Equal(1, statsMcp.Total);
        Assert.Equal("mcp failure", statsMcp.Categories[0].Examples[0].Reason);

        var statsApi = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, null, "API");
        Assert.Equal(1, statsApi.Total);
        Assert.Equal("api failure", statsApi.Categories[0].Examples[0].Reason);

        var statsNone = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, null, "unknown");
        Assert.Equal(0, statsNone.Total);
    }

    [Fact]
    public async Task Worker_filter_matches_any_subtask_worker_case_insensitive()
    {
        var job1Created = JobCreatedEvent(1, "job1", Now.AddHours(-3), "api");
        var job1Plan = PlanCreatedEvent(2, "job1", [("sub-1", "worker-a"), ("sub-2", "worker-b")], Now.AddHours(-3));
        var job1Subtask1 = SubtaskScheduledEvent(3, "job1", "sub-1", "task-1", "worker-a", Now.AddHours(-3));
        var job1Subtask2 = SubtaskScheduledEvent(4, "job1", "sub-2", "task-2", "worker-b", Now.AddHours(-3));
        var job1Failed = JobFailedEvent(5, "job1", Now.AddHours(-3), new JobFailed("failure 1", [], Category: FailureCategory.Infra));

        var job2Created = JobCreatedEvent(6, "job2", Now.AddHours(-2), "api");
        var job2Plan = PlanCreatedEvent(7, "job2", [("sub-1", "worker-c")], Now.AddHours(-2));
        var job2Subtask = SubtaskScheduledEvent(8, "job2", "sub-1", "task-1", "worker-c", Now.AddHours(-2));
        var job2Failed = JobFailedEvent(9, "job2", Now.AddHours(-2), new JobFailed("failure 2", [], Category: FailureCategory.Permission));

        var job3Created = JobCreatedEvent(10, "job3", Now.AddHours(-1), "api");
        var job3Plan = PlanCreatedEvent(11, "job3", [("sub-1", "WORKER-A"), ("sub-2", "worker-d")], Now.AddHours(-1));
        var job3Subtask1 = SubtaskScheduledEvent(12, "job3", "sub-1", "task-1", "WORKER-A", Now.AddHours(-1));
        var job3Subtask2 = SubtaskScheduledEvent(13, "job3", "sub-2", "task-2", "worker-d", Now.AddHours(-1));
        var job3Failed = JobFailedEvent(14, "job3", Now.AddHours(-1), new JobFailed("failure 3", [], Category: FailureCategory.Quota));

        var store = new FakeEventStore(
            job1Created, job1Plan, job1Subtask1, job1Subtask2, job1Failed,
            job2Created, job2Plan, job2Subtask, job2Failed,
            job3Created, job3Plan, job3Subtask1, job3Subtask2, job3Failed);

        var statsWorkerA = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, "worker-a");
        Assert.Equal(2, statsWorkerA.Total);
        var jobIds = statsWorkerA.Categories.SelectMany(c => c.Examples.Select(e => e.JobId)).ToList();
        Assert.Contains("job1", jobIds);
        Assert.Contains("job3", jobIds);

        var statsWorkerC = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, "WORKER-C");
        Assert.Equal(1, statsWorkerC.Total);
        Assert.Equal("job2", statsWorkerC.Categories[0].Examples[0].JobId);

        var statsUnknown = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, "unknown-worker");
        Assert.Equal(0, statsUnknown.Total);
    }

    [Fact]
    public async Task Needs_human_reason_uses_newest_task_failed_without_needs_human()
    {
        var store = new FakeEventStore(
            JobFailedEvent(1, "job1", Now.AddHours(-3), new JobFailed("needs_human", [], Category: FailureCategory.Other)),
            TaskFailedEvent(2, "job1", "t1", Now.AddHours(-4), new TaskFailed("worker_denied: acp worker requested permission", FailureCategory.Permission)),
            TaskFailedEvent(3, "job1", "t2", Now.AddHours(-2), new TaskFailed("needs_human", FailureCategory.Other)),
            TaskFailedEvent(4, "job1", "t3", Now.AddHours(-1), new TaskFailed("stuck_loop", FailureCategory.Loop)));

        var stats = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7);

        Assert.Equal(1, stats.Total);
        var loopCat = Assert.Single(stats.Categories);
        Assert.Equal("loop", loopCat.Category);
        Assert.Equal("stuck_loop", loopCat.Examples[0].Reason);
    }

    [Fact]
    public async Task Category_recompute_for_loop_and_other_picks_up_classifier_fixes()
    {
        var store = new FakeEventStore(
            JobFailedEvent(1, "job1", Now.AddHours(-3), new JobFailed("stuck_loop", [], Category: FailureCategory.Other)),
            JobFailedEvent(2, "job2", Now.AddHours(-2), new JobFailed("worker_denied: acp worker requested permission", [], Category: FailureCategory.Loop)),
            JobFailedEvent(3, "job3", Now.AddHours(-1), new JobFailed("completely unknown error", [], Category: FailureCategory.Other)));

        var stats = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7);

        Assert.Equal(3, stats.Total);
        var categories = stats.Categories.Select(c => c.Category).OrderBy(x => x).ToList();
        Assert.Equal(["loop", "other", "permission"], categories);
        var loopCat = stats.Categories.First(c => c.Category == "loop");
        Assert.Equal("stuck_loop", loopCat.Examples[0].Reason);
        var permCat = stats.Categories.First(c => c.Category == "permission");
        Assert.Equal("worker_denied: acp worker requested permission", permCat.Examples[0].Reason);
    }

    [Fact]
    public async Task Combined_filters_work_together()
    {
        var job1Created = JobCreatedEvent(1, "job1", Now.AddHours(-3), "ui");
        var job1Plan = PlanCreatedEvent(2, "job1", [("sub-1", "worker-a")], Now.AddHours(-3));
        var job1Subtask = SubtaskScheduledEvent(3, "job1", "sub-1", "task-1", "worker-a", Now.AddHours(-3));
        var job1Failed = JobFailedEvent(4, "job1", Now.AddHours(-3), new JobFailed("failure 1", [], Category: FailureCategory.Infra));

        var job2Created = JobCreatedEvent(5, "job2", Now.AddHours(-2), "ui");
        var job2Plan = PlanCreatedEvent(6, "job2", [("sub-1", "worker-b")], Now.AddHours(-2));
        var job2Subtask = SubtaskScheduledEvent(7, "job2", "sub-1", "task-1", "worker-b", Now.AddHours(-2));
        var job2Failed = JobFailedEvent(8, "job2", Now.AddHours(-2), new JobFailed("failure 2", [], Category: FailureCategory.Permission));

        var job3Created = JobCreatedEvent(9, "job3", Now.AddHours(-1), "cli");
        var job3Plan = PlanCreatedEvent(10, "job3", [("sub-1", "worker-a")], Now.AddHours(-1));
        var job3Subtask = SubtaskScheduledEvent(11, "job3", "sub-1", "task-1", "worker-a", Now.AddHours(-1));
        var job3Failed = JobFailedEvent(12, "job3", Now.AddHours(-1), new JobFailed("failure 3", [], Category: FailureCategory.Quota));

        var store = new FakeEventStore(
            job1Created, job1Plan, job1Subtask, job1Failed,
            job2Created, job2Plan, job2Subtask, job2Failed,
            job3Created, job3Plan, job3Subtask, job3Failed);

        var stats = await StatsEndpoints.BuildErrorStatsAsync(store, Now, 7, CancellationToken.None, "worker-a", "ui");
        Assert.Equal(1, stats.Total);
        Assert.Equal("job1", stats.Categories[0].Examples[0].JobId);
    }

    private static TaskEvent PlanCreatedEvent(long id, string jobId, (string SubtaskId, string Worker)[] subtasks, DateTimeOffset at)
    {
        var plan = new Plan(subtasks.Select(s => new Subtask(s.SubtaskId, "", "", [], [], "", s.Worker)).ToList());
        var created = new PlanCreated(1, plan, [], [], null, null, null, null);
        return new TaskEvent(id, jobId, 1, JobEventTypes.PlanCreated, at,
            JsonSerializer.SerializeToElement(created, CapatazJson.Options), JobId: jobId);
    }

    private static TaskEvent JobCreatedEvent(long id, string jobId, DateTimeOffset at, string channel)
    {
        var created = new JobCreated("", "", null, null, [], "HEAD", "", false, Origin: new JobOrigin(channel));
        return new TaskEvent(id, jobId, 1, JobEventTypes.JobCreated, at,
            JsonSerializer.SerializeToElement(created, CapatazJson.Options), JobId: jobId);
    }

    private static TaskEvent SubtaskScheduledEvent(long id, string jobId, string subtaskId, string taskId, string worker, DateTimeOffset at)
    {
        var scheduled = new SubtaskScheduled(subtaskId, taskId, worker, "branch", [], null);
        return new TaskEvent(id, taskId, 1, JobEventTypes.SubtaskScheduled, at,
            JsonSerializer.SerializeToElement(scheduled, CapatazJson.Options), JobId: jobId, SubtaskId: subtaskId);
    }

    private static TaskEvent JobFailedEvent(long id, string jobId, DateTimeOffset at, JobFailed payload) =>
        new(id, jobId, (int)id, JobEventTypes.JobFailed, at,
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), JobId: jobId);

    private static TaskEvent TaskFailedEvent(long id, string jobId, string taskId, DateTimeOffset at, TaskFailed payload) =>
        new(id, taskId, (int)id, EventTypes.TaskFailed, at,
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), JobId: jobId, SubtaskId: taskId);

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
