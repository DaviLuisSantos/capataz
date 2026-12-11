using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public class EventStoreTests
{
    private static async Task<(IDbContextFactory<CapatazDbContext> Factory, SqliteEventStore Store, TaskEventHub Hub)> CreateAsync(TempDir dir)
    {
        var paths = new DataPaths(dir.Path);
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        var hub = new TaskEventHub();
        return (factory, new SqliteEventStore(factory, hub, TimeProvider.System), hub);
    }

    [Fact]
    public async Task Appends_with_per_task_sequence_and_publishes_live()
    {
        using var dir = new TempDir();
        var (_, store, hub) = await CreateAsync(dir);
        using var sub = hub.Subscribe("a");

        await store.AppendAsync("a", EventTypes.TaskCreated, new TaskCreated("r", "p", "fake", "t", 1, "HEAD", "c"));
        await store.AppendAsync("b", EventTypes.TaskCreated, new TaskCreated("r", "p", "fake", "t", 1, "HEAD", "c"));
        await store.AppendAsync("a", EventTypes.TaskFailed, new TaskFailed("x"));

        var a = await store.ReadAsync("a");
        Assert.Equal([1, 2], a.Select(e => e.Seq));
        Assert.Equal("x", a[1].GetPayload<TaskFailed>().Reason);
        Assert.Equal([2], (await store.ReadAsync("a", afterSeq: 1)).Select(e => e.Seq));
        Assert.Equal(["a", "b"], (await store.ListTaskIdsAsync()).Order());

        Assert.True(sub.Reader.TryRead(out var first));
        Assert.True(sub.Reader.TryRead(out var second));
        Assert.Equal((1, 2), (first.Seq!.Value, second.Seq!.Value));
        Assert.False(sub.Reader.TryRead(out _)); // events of task b are not delivered to a's subscriber
    }

    [Fact]
    public async Task Append_with_scope_records_it_and_unscoped_append_inherits_it()
    {
        using var dir = new TempDir();
        var (_, store, _) = await CreateAsync(dir);

        var first = await store.AppendAsync("t1", EventTypes.TaskCreated,
            new TaskCreated("r", "p", "fake", null, 1, "HEAD", "c"), new EventScope("j1", "s1"));
        var second = await store.AppendAsync("t1", EventTypes.TaskFailed, new TaskFailed("x"));
        var plain = await store.AppendAsync("t2", EventTypes.TaskFailed, new TaskFailed("y"));

        Assert.Equal(("j1", "s1"), (first.JobId, first.SubtaskId));
        Assert.Equal(("j1", "s1"), (second.JobId, second.SubtaskId));
        Assert.Null(plain.JobId);
        Assert.Null(plain.SubtaskId);
        var reread = await store.ReadAsync("t1");
        Assert.All(reread, e => Assert.Equal(("j1", "s1"), (e.JobId, e.SubtaskId)));
    }

    [Fact]
    public async Task ReadJobAsync_returns_job_and_subtask_events_ordered_by_id_after_afterId()
    {
        using var dir = new TempDir();
        var (_, store, _) = await CreateAsync(dir);

        await store.AppendAsync("j1", JobEventTypes.JobCreated, new JobFailed("a", []), new EventScope("j1", null));
        await store.AppendAsync("other", EventTypes.TaskFailed, new TaskFailed("noise"));
        var t = await store.AppendAsync("t1", EventTypes.TaskFailed, new TaskFailed("b"), new EventScope("j1", "s1"));
        await store.AppendAsync("j1", JobEventTypes.JobFailed, new JobFailed("c", []));
        await store.AppendAsync("j2", JobEventTypes.JobCreated, new JobFailed("d", []), new EventScope("j2", null));

        var all = await store.ReadJobAsync("j1");
        Assert.Equal(["j1", "t1", "j1"], all.Select(e => e.TaskId));
        Assert.Equal(all.Select(e => e.Id).Order(), all.Select(e => e.Id));

        var after = await store.ReadJobAsync("j1", afterId: t.Id);
        Assert.Equal([JobEventTypes.JobFailed], after.Select(e => e.Type));
    }

    [Fact]
    public async Task ListTaskIdsAsync_excludes_the_route_shadow_stream()
    {
        // A shadow record without a job lands in its own stream; read as a task, it stopped the server at start.
        using var dir = new TempDir();
        var (_, store, _) = await CreateAsync(dir);

        await store.AppendAsync(Capataz.Core.Routing.EventStoreRouteShadowSink.StreamId,
            Capataz.Core.Routing.EventStoreRouteShadowSink.EventType, new TaskFailed("shadow"));
        await store.AppendAsync("t1", EventTypes.TaskCreated, new TaskCreated("r", "p", "fake", "t", 1, "HEAD", "c"));

        Assert.Equal(["t1"], await store.ListTaskIdsAsync());
    }

    [Fact]
    public async Task ListTaskIdsAsync_excludes_job_streams_and_ListJobIdsAsync_lists_them()
    {
        using var dir = new TempDir();
        var (_, store, _) = await CreateAsync(dir);

        await store.AppendAsync("j1", JobEventTypes.JobCreated, new JobFailed("a", []), new EventScope("j1", null));
        await store.AppendAsync("j1", JobEventTypes.JobFailed, new JobFailed("b", []));
        await store.AppendAsync("t1", EventTypes.TaskFailed, new TaskFailed("x"), new EventScope("j1", "s1"));
        await store.AppendAsync("solo", EventTypes.TaskFailed, new TaskFailed("y"));

        Assert.Equal(["solo", "t1"], (await store.ListTaskIdsAsync()).Order());
        Assert.Equal(["j1"], await store.ListJobIdsAsync());
    }

    [Fact]
    public async Task Hub_delivers_scoped_events_to_job_subscribers_with_global_id()
    {
        using var dir = new TempDir();
        var (_, store, hub) = await CreateAsync(dir);
        using var job = hub.SubscribeJob("j1");
        using var task = hub.Subscribe("t1");

        var e = await store.AppendAsync("t1", EventTypes.TaskFailed, new TaskFailed("x"), new EventScope("j1", "s1"));
        await store.AppendAsync("other", EventTypes.TaskFailed, new TaskFailed("y"));

        Assert.True(job.Reader.TryRead(out var viaJob));
        Assert.True(task.Reader.TryRead(out var viaTask));
        Assert.Equal((e.Id, "j1", "s1"), (viaJob.Id, viaJob.JobId, viaJob.SubtaskId));
        Assert.Equal(e.Id, viaTask.Id);
        Assert.False(job.Reader.TryRead(out _));
    }

    [Fact]
    public void WorkerPrompts_EnsureEditOnly_is_idempotent()
    {
        var once = WorkerPrompts.EnsureEditOnly("do it");
        Assert.EndsWith(WorkerPrompts.EditOnly, once);
        Assert.Equal(once, WorkerPrompts.EnsureEditOnly(once));
    }

    [Fact]
    public async Task ReadByTypes_filters_by_type_and_time_range()
    {
        using var dir = new TempDir();
        var (_, store, _) = await CreateAsync(dir);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        await store.AppendAsync("a", EventTypes.TaskCreated, new TaskCreated("r", "p", "fake", "t", 1, "HEAD", "c"));
        await store.AppendAsync("a", EventTypes.TaskFailed, new TaskFailed("x"));
        await store.AppendAsync("b", EventTypes.TaskFailed, new TaskFailed("y"));
        var after = DateTimeOffset.UtcNow.AddMinutes(1);

        var failed = await store.ReadByTypesAsync([EventTypes.TaskFailed], before, after);
        Assert.Equal(["x", "y"], failed.Select(e => e.GetPayload<TaskFailed>().Reason));

        var both = await store.ReadByTypesAsync([EventTypes.TaskFailed, EventTypes.TaskCreated], before, after);
        Assert.Equal(3, both.Count);

        Assert.Empty(await store.ReadByTypesAsync([EventTypes.TaskFailed], before.AddHours(-2), before));
        Assert.Empty(await store.ReadByTypesAsync([EventTypes.TaskFailed], after, after.AddHours(1)));
    }

    [Fact]
    public async Task Database_rejects_updates_and_deletes()
    {
        using var dir = new TempDir();
        var (factory, store, _) = await CreateAsync(dir);
        await store.AppendAsync("a", EventTypes.TaskCreated, new TaskCreated("r", "p", "fake", "t", 1, "HEAD", "c"));

        await using var db = await factory.CreateDbContextAsync();
        var update = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE events SET type = 'x'"));
        Assert.Contains("append-only", update.Message);
        var delete = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM events"));
        Assert.Contains("append-only", delete.Message);

        var row = await db.Events.SingleAsync();
        row.Type = "tampered";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }
}
