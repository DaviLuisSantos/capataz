using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Xunit;

namespace Capataz.Tests;

public class MemberPoolSessionTests
{
    [Fact]
    public async Task GetAsync_ShouldReturnNullWhenNoSession()
    {
        var store = new TeamEventStore();
        var pool = new MemberPool(store, TimeProvider.System);

        var result = await pool.GetAsync("job-1", "alice");
        Assert.Null(result);
    }

    [Fact]
    public async Task GetAsync_ShouldCacheSession()
    {
        var store = new TeamEventStore();
        var pool = new MemberPool(store, TimeProvider.System);

        var session = new MemberSession("alice", "worker1", "", "idle", DateTimeOffset.UtcNow);
        await store.AppendAsync("job-1", JobEventTypes.TeamMemberSession, new TeamMemberSession(session, null), new Capataz.Core.Persistence.EventScope("job-1", null));
        var result1 = await pool.GetAsync("job-1", "alice");
        var result2 = await pool.GetAsync("job-1", "alice");
        Assert.Same(result1, result2);
    }

    [Fact]
    public async Task StartAsync_ShouldReusePriorSessionWhenWorkerMatches()
    {
        var store = new TeamEventStore();
        var pool = new MemberPool(store, TimeProvider.System);

        var priorSession = new MemberSession("alice", "worker1", "session-1", "running", DateTimeOffset.UtcNow);
        await store.AppendAsync("job-1", JobEventTypes.TeamMemberSession, new TeamMemberSession(priorSession, null), new Capataz.Core.Persistence.EventScope("job-1", null));

        var result = await pool.StartAsync("job-1", "alice", "worker1");
        Assert.NotNull(result);
        Assert.Equal("worker1", result!.Worker);
        Assert.Equal("session-1", result.SessionId);
    }

    [Fact]
    public async Task StartAsync_ShouldCreateNewSessionWhenWorkerChanges()
    {
        var store = new TeamEventStore();
        var pool = new MemberPool(store, TimeProvider.System);

        var priorSession = new MemberSession("alice", "old-worker", "session-1", "running", DateTimeOffset.UtcNow);
        await store.AppendAsync("job-1", JobEventTypes.TeamMemberSession, new TeamMemberSession(priorSession, null), new Capataz.Core.Persistence.EventScope("job-1", null));

        var result = await pool.StartAsync("job-1", "alice", "new-worker");
        Assert.Null(result);
        result = await pool.GetAsync("job-1", "alice");
        Assert.Equal("new-worker", result!.Worker);
        Assert.Equal("", result.SessionId);
    }

    [Fact]
    public async Task IdleAsync_ShouldSaveIdleSession()
    {
        var store = new TeamEventStore();
        var pool = new MemberPool(store, TimeProvider.System);

        await pool.IdleAsync("job-1", "alice", "worker1", "session-1", "summary-1");

        var result = await pool.GetAsync("job-1", "alice");
        Assert.NotNull(result);
        Assert.Equal("idle", result!.Status);
        Assert.Equal("session-1", result.SessionId);
        Assert.Equal("summary-1", pool.Summary("job-1", "alice"));
    }
}
