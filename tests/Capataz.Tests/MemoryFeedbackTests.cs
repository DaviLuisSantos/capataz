using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

/// <summary>Tests for <see cref="MemoryFeedbackCollector"/>.</summary>
public class MemoryFeedbackTests
{
    /// <summary>Keeps the votes applied, so these tests do not depend on the rules of the store.</summary>
    private sealed class RecordingMemory : IRepoMemoryStore
    {
        public List<(long Id, bool Useful)> Votes { get; } = [];

        public Task AddAsync(RepoMemoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepoMemoryItem>>([]);

        public Task FeedbackAsync(long id, bool useful, DateTimeOffset now, CancellationToken ct)
        {
            Votes.Add((id, useful));
            return Task.CompletedTask;
        }
    }

    private static async Task<SqliteEventStore> EventsAsync(TempDir dir)
    {
        var paths = new DataPaths(dir.Path);
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        return new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
    }

    private static Task Append<T>(SqliteEventStore store, string type, T payload) =>
        store.AppendAsync("j1", type, payload, new EventScope("j1", null));

    private static Task Injected(SqliteEventStore store, bool heldOut, params string[] ids) =>
        Append(store, JobEventTypes.MemoryInjected,
            new MemoryInjected([.. ids.Select(id => new MemoryInjectedItem(id, "memory", 1, "texto"))], heldOut));

    private static Task Finished(SqliteEventStore store, string votes) =>
        Append(store, EventTypes.WorkerFinished,
            new WorkerFinished(0, null, 10, false, false, $"feito\nMEMORY: {votes}\nSTATUS: complete"));

    [Fact]
    public async Task Only_included_memories_are_voted_once_per_job_and_wrong_wins()
    {
        using var dir = new TempDir();
        var events = await EventsAsync(dir);
        await Injected(events, heldOut: false, "m1", "m2", "e:other");
        await Injected(events, heldOut: true, "m3");
        await Finished(events, "m1=useful, m3=useful, m9=wrong");
        await Finished(events, "m1=wrong, m2=useful, e:other=useful");
        await Finished(events, "m1=useful");
        await Append(events, JobEventTypes.JobCompleted, new JobCompleted(false, [], []));
        var memory = new RecordingMemory();
        var collector = new MemoryFeedbackCollector(events, memory, TimeProvider.System);

        await collector.CollectAsync("j1", default);
        await collector.CollectAsync("j1", default);

        Assert.Equal([(1L, false), (2L, true)], memory.Votes.AsEnumerable());
        var recorded = Assert.Single(await events.ReadJobAsync("j1"), e => e.Type == JobEventTypes.MemoryFeedback);
        Assert.Equal(
            [new MemoryVote("m1", false), new MemoryVote("m2", true)],
            recorded.GetPayload<MemoryFeedback>().Votes.AsEnumerable());
    }
}
