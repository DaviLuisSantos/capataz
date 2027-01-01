using Capataz.Tests.Support;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RepoMemoryServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private sealed class SettableTime : TimeProvider
    {
        public DateTimeOffset Value { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => Value;
    }

    private sealed class NoMemory : IRepoMemoryStore
    {
        public Task AddAsync(RepoMemoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepoMemoryItem>>([]);
    }

    private sealed class NoEpisodes : IEpisodeStore
    {
        public Task UpsertAsync(JobEpisode episode, CancellationToken ct) => Task.CompletedTask;

        public Task<JobEpisode?> GetAsync(string jobId, CancellationToken ct) => Task.FromResult<JobEpisode?>(null);

        public Task<IReadOnlySet<string>> KnownJobIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    private sealed class CountingEpisodes(IEpisodeStore inner) : IEpisodeStore
    {
        public int Upserts;

        public Task UpsertAsync(JobEpisode episode, CancellationToken ct)
        {
            Upserts++;
            return inner.UpsertAsync(episode, ct);
        }

        public Task<JobEpisode?> GetAsync(string jobId, CancellationToken ct) => inner.GetAsync(jobId, ct);

        public Task<IReadOnlySet<string>> KnownJobIdsAsync(CancellationToken ct) => inner.KnownJobIdsAsync(ct);
    }

    private sealed class CountingStore : IEventStore
    {
        public int Reads;

        /// <summary>When set, the sweep read blocks its thread until it is released, as a slow SQLite query would.</summary>
        public ManualResetEventSlim? Release;

        public ManualResetEventSlim Sweeping { get; } = new();

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult<IReadOnlyList<TaskEvent>>([]);
        }

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(
            IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
            Sweeping.Set();
            Release?.Wait(TimeSpan.FromSeconds(10), ct);
            return Task.FromResult<IReadOnlyList<TaskEvent>>([]);
        }
    }

    private static StreamEvent Event(string type, bool durable = true, string jobId = "job-1") =>
        new("t", durable ? 1 : null, type, DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(new { }), jobId);

    private static RepoMemoryService Service(
        IEventStore store, IRepoMemoryStore memory, IEpisodeStore episodes, bool enabled = true)
    {
        var options = Options.Create(new CapatazOptions { Memory = new RepoMemoryOptions { Enabled = enabled } });
        var time = new SettableTime();
        return new RepoMemoryService(
            new TaskEventHub(),
            Build.RepoMemoryConsolidator(store, memory, options, time),
            new MemoryFeedbackCollector(store, memory, time),
            memory,
            episodes,
            store,
            // The jobs of these tests have no project, so nothing is asked of the stores.
            new ProjectGate(null!, null!, null!, time),
            options,
            time,
            NullLogger<RepoMemoryService>.Instance);
    }

    private static async Task<(PooledDbContextFactory<CapatazDbContext> Factory, SqliteEventStore Events, SettableTime Clock)>
        CreateAsync(TempDir dir)
    {
        var paths = new DataPaths(dir.Path);
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        var clock = new SettableTime();
        return (factory, new SqliteEventStore(factory, new TaskEventHub(), clock), clock);
    }

    private static Task Append<T>(SqliteEventStore store, string jobId, string type, T payload) =>
        store.AppendAsync(jobId, type, payload, new EventScope(jobId, null));

    private static Task Created(SqliteEventStore store, string jobId) =>
        Append(store, jobId, JobEventTypes.JobCreated,
            new JobCreated("C:/repo", "corrigir o login", null, null, ["cheap"], "HEAD", "abc", false));

    private static Task Completed(SqliteEventStore store, string jobId) =>
        Append(store, jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], []));

    private static async Task<int> CountAsync(SqliteEventStore store, string jobId, string type) =>
        (await store.ReadJobAsync(jobId)).Count(e => e.Type == type);

    [Fact]
    public async Task Reacts_only_to_durable_terminal_job_events()
    {
        var store = new CountingStore();
        var service = Service(store, new NoMemory(), new NoEpisodes());

        await service.HandleAsync(Event(JobEventTypes.JobCreated), CancellationToken.None);
        await service.HandleAsync(Event(JobEventTypes.JobCompleted, durable: false), CancellationToken.None);
        Assert.Equal(0, store.Reads);

        // The pause of the project, consolidation, feedback and episode each read the job; a cancelled one only gets its episode.
        await service.HandleAsync(Event(JobEventTypes.JobCompleted), CancellationToken.None);
        await service.HandleAsync(Event(JobEventTypes.JobFailed), CancellationToken.None);
        await service.HandleAsync(Event(JobEventTypes.JobCancelled), CancellationToken.None);
        Assert.Equal(9, store.Reads);
    }

    [Fact]
    public async Task Does_nothing_when_memory_is_disabled()
    {
        var store = new CountingStore();
        var service = Service(store, new NoMemory(), new NoEpisodes(), enabled: false);

        await service.HandleAsync(Event(JobEventTypes.JobCompleted), CancellationToken.None);
        await service.SweepAsync(CancellationToken.None);

        Assert.Equal(0, store.Reads);
        Assert.False(store.Sweeping.IsSet);
    }

    [Fact]
    public async Task The_sweep_records_what_is_missing_and_a_second_one_writes_nothing()
    {
        using var dir = new TempDir();
        var (factory, events, clock) = await CreateAsync(dir);
        await using var sqlite = new SqliteEpisodeStore(factory);
        var episodes = new CountingEpisodes(sqlite);

        clock.Value = Now.AddDays(-30);
        await Created(events, "old");
        await Completed(events, "old");
        clock.Value = Now.AddDays(-1);
        await Created(events, "recent");
        await Completed(events, "recent");
        await Created(events, "cancelled");
        await Append(events, "cancelled", JobEventTypes.JobCancelled, new JobCancelled("parado", []));
        await Created(events, "running");
        var service = Service(events, new NoMemory(), episodes);

        await service.SweepAsync(CancellationToken.None);
        await service.SweepAsync(CancellationToken.None);

        Assert.Equal(3, episodes.Upserts);
        Assert.Equal(["cancelled", "old", "recent"], (await episodes.KnownJobIdsAsync(default)).Order().AsEnumerable());
        Assert.Equal(0, await CountAsync(events, "old", JobEventTypes.MemoryConsolidated));
        Assert.Equal(1, await CountAsync(events, "recent", JobEventTypes.MemoryConsolidated));
        Assert.Equal(0, await CountAsync(events, "cancelled", JobEventTypes.MemoryConsolidated));
    }

    [Fact]
    public async Task A_discarded_job_loses_its_memories_and_its_episode_says_so()
    {
        using var dir = new TempDir();
        var (factory, events, _) = await CreateAsync(dir);
        await using var memory = new SqliteRepoMemoryStore(factory);
        await using var episodes = new SqliteEpisodeStore(factory);
        await memory.AddAsync(new RepoMemoryItem(
            "repo", "negative", "validar o token antes de gravar", ["src/A.cs"], "j1", Now, Now.AddDays(10)), default);
        await Created(events, "j1");
        await Completed(events, "j1");
        await Append(events, "j1", JobEventTypes.JobDiscarded, new JobDiscarded([]));

        await Service(events, memory, episodes).HandleAsync(Event(JobEventTypes.JobDiscarded, jobId: "j1"), default);

        Assert.Equal(MemoryStatuses.Rejected, Assert.Single(await memory.ListAsync(new MemoryQuery(), default)).Status);
        Assert.Equal("discarded", (await episodes.GetAsync("j1", default))?.Outcome);
    }

    [Fact]
    public async Task Starting_does_not_wait_for_the_sweep()
    {
        using var release = new ManualResetEventSlim();
        var store = new CountingStore { Release = release };
        using var service = Service(store, new NoMemory(), new NoEpisodes());

        await Task.Run(() => service.StartAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(store.Sweeping.Wait(TimeSpan.FromSeconds(5)));
        release.Set();
        await service.StopAsync(CancellationToken.None);
    }
}
