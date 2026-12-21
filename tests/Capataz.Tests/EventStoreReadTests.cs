using System.Diagnostics;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Capataz.Tests;

public sealed class EventStoreReadTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"capataz-read-{Guid.NewGuid():N}.db");

    private sealed class Factory(string file) : IDbContextFactory<CapatazDbContext>
    {
        public CapatazDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={file}").Options);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();

    private async Task<(Factory, SqliteEventStore)> OpenAsync()
    {
        var factory = new Factory(_file);
        await using var db = factory.CreateDbContext();
        await Capataz.Tests.Support.TestDb.MigrateAsync(db);
        return (factory, new SqliteEventStore(factory, new TaskEventHub(), _clock));
    }

    [Fact]
    public async Task Date_range_is_filtered_by_the_database_down_to_the_tick()
    {
        var (_, store) = await OpenAsync();
        var start = _clock.Now;
        // Whole seconds are stored without a fraction: the text order must still match the time order.
        foreach (var ticks in new long[] { 0, 1, TimeSpan.TicksPerSecond / 2, TimeSpan.TicksPerSecond })
        {
            _clock.Now = start.AddTicks(ticks);
            await store.AppendAsync("t", "x", new { n = ticks });
        }

        var found = await store.ReadByTypesAsync(["x"], start.AddTicks(1), start.AddSeconds(1));

        Assert.Equal([start.AddTicks(1), start.AddMilliseconds(500)], found.Select(e => e.OccurredAt));
    }

    [Fact]
    public async Task Startup_lists_only_unfinished_streams_and_every_repository()
    {
        var (_, store) = await OpenAsync();
        async Task Job(string id, params string[] types)
        {
            foreach (var type in types)
                await store.AppendAsync(id, type, new { repoPath = "repo-" + id }, new EventScope(id, null));
        }
        await Job("done", JobEventTypes.JobCreated, JobEventTypes.JobCompleted);
        await Job("open", JobEventTypes.JobCreated);
        await Job("resumed", JobEventTypes.JobCreated, JobEventTypes.JobFailed, JobEventTypes.JobResumed);
        await store.AppendAsync("t-done", EventTypes.TaskCreated, new { repoPath = "repo-t" });
        await store.AppendAsync("t-done", EventTypes.TaskFailed, new { });
        await store.AppendAsync("t-open", EventTypes.TaskCreated, new { repoPath = "repo-t" });

        Assert.Equal(["open", "resumed"], await store.ListUnfinishedJobIdsAsync());
        Assert.Equal(["t-open"], await store.ListUnfinishedTaskIdsAsync());
        Assert.Equal(["repo-done", "repo-open", "repo-resumed", "repo-t"], (await store.ListRepoPathsAsync()).Order());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Measure_reads_on_a_large_log()
    {
        var (factory, store) = await OpenAsync();
        await using (var db = factory.CreateDbContext())
        {
            // 5,000 finished jobs of 40 events each, 1 KB of payload per event.
            await db.Database.ExecuteSqlRawAsync("""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 199999)
                INSERT INTO events (taskId, seq, type, occurredAt, payload, jobId)
                SELECT 'j' || (i / 40), i % 40 + 1,
                    CASE i % 40 WHEN 0 THEN 'job.created' WHEN 39 THEN 'job.completed' ELSE 'worker.output' END,
                    strftime('%Y-%m-%d %H:%M:%S', 1735689600 + i * 60, 'unixepoch') || '+00:00',
                    '{{"repoPath":"r","pad":"' || hex(zeroblob(500)) || '"}}', 'j' || (i / 40)
                FROM n
                """);
        }

        var recent = new DateTimeOffset(2025, 5, 18, 0, 0, 0, TimeSpan.Zero);
        async Task Time(string label, Func<Task> read)
        {
            var clock = Stopwatch.StartNew();
            await read();
            output.WriteLine($"{label}: {clock.ElapsedMilliseconds} ms");
        }

        async Task Startup(Func<Task<IReadOnlyList<string>>> list)
        {
            foreach (var id in await list())
                await store.ReadJobAsync(id);
        }

        await Time("startup, every job (before)", () => Startup(() => store.ListJobIdsAsync()));
        await Time("startup, unfinished only (after)", async () =>
        {
            await store.ListRepoPathsAsync();
            await store.ListUnfinishedTaskIdsAsync();
            await Startup(() => store.ListUnfinishedJobIdsAsync());
        });
        await Time("date range, filtered in memory (before)", async () =>
        {
            await using var db = factory.CreateDbContext();
            var rows = await db.Events.AsNoTracking().Where(x => x.Type == "job.completed").ToListAsync();
            _ = rows.Where(r => r.OccurredAt >= recent).ToList();
        });
        await Time("date range, filtered in SQL (after)",
            () => store.ReadByTypesAsync(["job.completed"], recent, DateTimeOffset.MaxValue));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }
}
