using Capataz.Tests.Support;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RepoMemoryServiceTests
{
    private sealed class NoMemory : IRepoMemoryStore
    {
        public Task AddAsync(RepoMemoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepoMemoryItem>>([]);
    }

    private sealed class CountingStore : IEventStore
    {
        public int Reads;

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
            IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static StreamEvent Event(string type, bool durable = true) =>
        new("t", durable ? 1 : null, type, DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(new { }), "job-1");

    private static RepoMemoryService Service(CountingStore store, bool enabled) =>
        new(new TaskEventHub(),
            Build.RepoMemoryConsolidator(store, new NoMemory(), Options.Create(new CapatazOptions()), TimeProvider.System),
            Options.Create(new CapatazOptions { Memory = new RepoMemoryOptions { Enabled = enabled } }),
            NullLogger<RepoMemoryService>.Instance);

    [Fact]
    public async Task Consolidates_only_terminal_job_events_when_enabled()
    {
        var store = new CountingStore();
        var service = Service(store, enabled: true);

        await service.HandleAsync(Event(JobEventTypes.JobCompleted), CancellationToken.None);
        await service.HandleAsync(Event(JobEventTypes.JobFailed), CancellationToken.None);
        await service.HandleAsync(Event(JobEventTypes.JobCreated), CancellationToken.None);
        await service.HandleAsync(Event(JobEventTypes.JobCompleted, durable: false), CancellationToken.None);

        Assert.Equal(2, store.Reads);
    }

    [Fact]
    public async Task Does_nothing_when_memory_is_disabled()
    {
        var store = new CountingStore();
        var service = Service(store, enabled: false);

        await service.HandleAsync(Event(JobEventTypes.JobCompleted), CancellationToken.None);

        Assert.Equal(0, store.Reads);
    }
}
