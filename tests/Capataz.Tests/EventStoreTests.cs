using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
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
