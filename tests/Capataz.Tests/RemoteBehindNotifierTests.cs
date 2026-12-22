using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

public sealed class RemoteBehindNotifierTests : IAsyncLifetime
{
    private const string JobId = "job-1";

    private static readonly RemoteBehind Behind = new("origin/main", "abc123");
    private static readonly JobCreated Created = new("repo", "Do it", null, null, ["codex"], "HEAD", "base", PlanOnly: false);

    private readonly TempDir _data = new("capataz-behind");
    private SqliteEventStore _store = null!;

    public async Task InitializeAsync()
    {
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={new DataPaths(_data.Path).DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        await AppendAsync(JobEventTypes.JobCreated, Created);
    }

    public Task DisposeAsync()
    {
        _data.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Behind_is_recorded_as_an_event_of_the_job()
    {
        await Notifier(Behind).StartAsync(JobId, Created);

        var last = (await ReadAsync())[^1];
        Assert.Equal(JobEventTypes.JobRemoteBehind, last.Type);
        Assert.Equal(Behind, last.GetPayload<RemoteBehind>());
    }

    [Fact]
    public async Task Nothing_is_recorded_when_the_checkout_is_not_behind()
    {
        await Notifier(null).StartAsync(JobId, Created);

        Assert.Single(await ReadAsync());
    }

    [Fact]
    public async Task The_projection_reads_behind_from_the_event()
    {
        await AppendAsync(JobEventTypes.JobRemoteBehind, Behind);

        Assert.Equal(Behind, JobProjection.Fold(await ReadAsync(), DateTimeOffset.UtcNow).Behind);
    }

    [Fact]
    public async Task A_finished_job_gets_no_late_event_and_keeps_its_status()
    {
        await AppendAsync(JobEventTypes.JobCompleted, new JobCompleted(false, [], []));

        await Notifier(Behind).StartAsync(JobId, Created);

        Assert.DoesNotContain(await ReadAsync(), e => e.Type == JobEventTypes.JobRemoteBehind);
        // Even if one slips in after the terminal event, the status stays.
        await AppendAsync(JobEventTypes.JobRemoteBehind, Behind);
        Assert.Equal(JobStatus.Completed, JobProjection.Fold(await ReadAsync(), DateTimeOffset.UtcNow).Status);
    }

    private RemoteBehindNotifier Notifier(RemoteBehind? answer) =>
        new(new FixedRemote(answer), _store, NullLogger<RemoteBehindNotifier>.Instance);

    private Task AppendAsync<T>(string type, T payload) =>
        _store.AppendAsync(JobId, type, payload, new EventScope(JobId, null));

    private Task<IReadOnlyList<TaskEvent>> ReadAsync() => _store.ReadJobAsync(JobId);

    private sealed class FixedRemote(RemoteBehind? answer) : IRemoteChecker
    {
        public Task<RemoteBehind?> CheckAsync(string repo, CancellationToken ct) => Task.FromResult(answer);
    }
}
