using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

/// <summary>The cache behind GET /jobs: read once, kept by the events on the hub, folded only for the page asked for.</summary>
public class JobListCacheTests : IAsyncLifetime
{
    private readonly TempDir _data = new("capataz-job-list");
    private CountingStore _store = null!;
    private TaskEventHub _hub = null!;

    /// <summary>Counts what reads the streams, and forwards everything to the real store.</summary>
    private sealed class CountingStore(IEventStore inner) : IEventStore
    {
        public int Reads;
        public int Lists;

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
            inner.AppendAsync(taskId, type, payload, ct);

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            inner.AppendAsync(streamId, type, payload, scope, ct);

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            inner.ReadAsync(taskId, afterSeq, ct);

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            return inner.ReadJobAsync(jobId, afterId, ct);
        }

        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Lists);
            return inner.ListJobIdsAsync(ct);
        }

        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => inner.ListTaskIdsAsync(ct);

        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            inner.ReadByTypesAsync(types, from, to, ct);
    }

    public async Task InitializeAsync()
    {
        var paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var dbFactory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await dbFactory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _hub = new TaskEventHub();
        _store = new CountingStore(new SqliteEventStore(dbFactory, _hub, TimeProvider.System));
    }

    public Task DisposeAsync()
    {
        _data.Dispose();
        return Task.CompletedTask;
    }

    private async Task<string> SeedJobAsync(string repo, string prompt, bool complete = true)
    {
        var id = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(id, null);
        await _store.AppendAsync(id, JobEventTypes.JobCreated,
            new JobCreated(repo, prompt, "dotnet test", null, ["dsh"], "HEAD", "abc", false), scope);
        if (complete)
            await _store.AppendAsync(id, JobEventTypes.JobCompleted, new JobCompleted(false, [], []), scope);
        await Task.Delay(5); // job ids are time-ordered
        return id;
    }

    [Fact]
    public async Task Lists_newest_first_and_filters_by_repo_before_folding()
    {
        var first = await SeedJobAsync("C:/work/a", "first");
        var other = await SeedJobAsync("C:/work/b", "other");
        var third = await SeedJobAsync("C:/work/a", "third");
        using var cache = Build.JobSummaryCache(_store, _hub);

        var all = await cache.ListAsync(10, null);
        Assert.Equal([third, other, first], all.Select(j => j.Id));
        Assert.All(all, j => Assert.True(j.IsTerminal));

        Assert.Equal([third], (await cache.ListAsync(1, null)).Select(j => j.Id));
        // The same repository written another way (case, separators, trailing slash).
        Assert.Equal([third, first], (await cache.ListAsync(10, "c:\\Work\\A\\")).Select(j => j.Id));
    }

    [Fact]
    public async Task A_paused_job_is_listed_as_paused()
    {
        var id = await SeedJobAsync("C:/work/a", "pause me", complete: false);
        var scope = new EventScope(id, null);
        await _store.AppendAsync(id, JobEventTypes.JobPauseRequested, new JobPauseRequested("ui"), scope);
        await _store.AppendAsync(id, JobEventTypes.JobCancelled, new JobCancelled("Cancelled.", []), scope);
        using var cache = Build.JobSummaryCache(_store, _hub);

        Assert.True(Assert.Single(await cache.ListAsync(10, null)).Paused);
    }

    [Fact]
    public async Task Does_not_read_the_streams_again_once_warm()
    {
        var old = await SeedJobAsync("C:/work/a", "old");
        using var cache = Build.JobSummaryCache(_store, _hub);
        await cache.ListAsync(10, null);
        var reads = _store.Reads;
        var lists = _store.Lists;
        Assert.True(reads >= 1);

        // Events written after the warm-up reach the list through the hub only.
        var running = await SeedJobAsync("C:/work/a", "running", complete: false);
        var scope = new EventScope(old, null);
        await _store.AppendAsync(old, JobEventTypes.JobDiscarded, new JobDiscarded(["capataz/x"]), scope);

        var after = await cache.ListAsync(10, null);
        await cache.ListAsync(10, "C:/work/a");

        Assert.Equal([running, old], after.Select(j => j.Id));
        Assert.False(after.Single(j => j.Id == running).IsTerminal);
        Assert.True(after.Single(j => j.Id == old).Discarded);
        // Only the finished job that got a new event reads its stream again (its events were released); nothing else does.
        Assert.Equal(reads + 1, _store.Reads);
        Assert.Equal(lists, _store.Lists);
    }

    [Fact]
    public async Task A_finished_job_releases_its_events_and_a_later_event_reloads_and_updates_the_summary()
    {
        var id = await SeedJobAsync("C:/work/a", "merge me");
        using var cache = Build.JobSummaryCache(_store, _hub);

        Assert.False(Assert.Single(await cache.ListAsync(10, null)).Merged);
        var afterWarmUp = _store.Reads;
        // Listed again: the summary is served from the cache, the stream is not read.
        Assert.False(Assert.Single(await cache.ListAsync(10, null)).Merged);
        Assert.Equal(afterWarmUp, _store.Reads);

        await _store.AppendAsync(id, JobEventTypes.JobMerged, new JobMerged("abc123", "ui"), new EventScope(id, null));

        // The events were let go, so the stream is read once more to fold the new event with the old ones.
        Assert.True(Assert.Single(await cache.ListAsync(10, null)).Merged);
        Assert.Equal(afterWarmUp + 1, _store.Reads);

        // The merged job is finished again: kept, not read again.
        Assert.True(Assert.Single(await cache.ListAsync(10, "c:/work/a")).Merged);
        Assert.Equal(afterWarmUp + 1, _store.Reads);
    }

    [Fact]
    public async Task Shows_a_job_while_it_is_preparing_and_follows_it_to_the_end()
    {
        using var cache = Build.JobSummaryCache(_store, _hub);
        await cache.ListAsync(10, null);

        var id = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(id, null);
        await _store.AppendAsync(id, JobEventTypes.JobAccepted,
            new JobAccepted(new CreateJobRequest("C:/work/a", "do it", null, null, null, null, null)), scope);

        var preparing = Assert.Single(await cache.ListAsync(10, "c:/work/a"));
        Assert.Equal(JobStatus.Preparing, preparing.Status);
        Assert.Equal("do it", preparing.Prompt);
        Assert.False(preparing.IsTerminal);

        await _store.AppendAsync(id, JobEventTypes.JobFailed, new JobFailed("preparing failed: boom", []), scope);

        var failed = Assert.Single(await cache.ListAsync(10, null));
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.True(failed.IsTerminal);
    }

    [Fact]
    public async Task Merge_and_a_subtask_event_of_the_job_update_the_summary()
    {
        var id = await SeedJobAsync("C:/work/a", "merge me");
        using var cache = Build.JobSummaryCache(_store, _hub);
        Assert.False(Assert.Single(await cache.ListAsync(10, null)).Merged);

        await _store.AppendAsync(id, JobEventTypes.JobMerged, new JobMerged("abc123", "ui"), new EventScope(id, null));
        // A subtask's own stream carries the job id too; it must not become a job of its own.
        await _store.AppendAsync("t1", EventTypes.WorkerStarted, new WorkerStarted("dsh"), new EventScope(id, "t1"));

        var summary = Assert.Single(await cache.ListAsync(10, null));
        Assert.True(summary.Merged);
    }
}
