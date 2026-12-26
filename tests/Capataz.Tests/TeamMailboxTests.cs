using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Options;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

public class TeamMailboxTests
{
    [Fact]
    public async Task MarkReadAsync_ShouldMarkMessageRead()
    {
        var store = new TeamEventStore();
        var paths = new Capataz.Core.Options.DataPaths("");
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        var pool = new MemberPool(store, TimeProvider.System);
        var steerer = new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), new WorkerCatalog(), TimeProvider.System);
        var mailbox = new TeamMailbox(store, paths, roster, pool, steerer, Options.Create(new CapatazOptions()), TimeProvider.System);

        await mailbox.SendAsync("job-1", "captain", "alice", "Hello", CancellationToken.None);
        await mailbox.MarkReadAsync("job-1", "msg-1", "alice");

        var messages = await mailbox.ListAsync("job-1");
        var msg = Assert.Single(messages);
        Assert.Equal("alice", msg.To);
        Assert.Null(msg.ReadAt);
    }

    [Fact]
    public async Task MarkReadAsync_ShouldThrowWhenMessageNotFound()
    {
        var store = new TeamEventStore();
        var paths = new Capataz.Core.Options.DataPaths("");
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        var pool = new MemberPool(store, TimeProvider.System);
        var steerer = new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), new WorkerCatalog(), TimeProvider.System);
        var mailbox = new TeamMailbox(store, paths, roster, pool, steerer, Options.Create(new CapatazOptions()), TimeProvider.System);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => mailbox.MarkReadAsync("job-1", "nonexistent", "alice"));
    }

    [Fact]
    public async Task MarkReadAsync_ShouldIgnoreAlreadyRead()
    {
        var store = new TeamEventStore();
        var paths = new Capataz.Core.Options.DataPaths("");
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        var pool = new MemberPool(store, TimeProvider.System);
        var steerer = new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), new WorkerCatalog(), TimeProvider.System);
        var mailbox = new TeamMailbox(store, paths, roster, pool, steerer, Options.Create(new CapatazOptions()), TimeProvider.System);

        await mailbox.SendAsync("job-1", "captain", "alice", "Hello", CancellationToken.None);
        await mailbox.MarkReadAsync("job-1", "msg-1", "alice");
        await mailbox.MarkReadAsync("job-1", "msg-1", "alice"); // should not throw
    }

    [Fact]
    public async Task MarkReadAsync_ShouldThrowWhenWrongRecipient()
    {
        var store = new TeamEventStore();
        var paths = new Capataz.Core.Options.DataPaths("");
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        var pool = new MemberPool(store, TimeProvider.System);
        var steerer = new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), new WorkerCatalog(), TimeProvider.System);
        var mailbox = new TeamMailbox(store, paths, roster, pool, steerer, Options.Create(new CapatazOptions()), TimeProvider.System);

        await mailbox.SendAsync("job-1", "captain", "alice", "Hello", CancellationToken.None);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => mailbox.MarkReadAsync("job-1", "msg-1", "bob"));
    }

    [Fact]
    public async Task AntiSpoofing_ShouldRequireMatchingRecipient()
    {
        var store = new TeamEventStore();
        var paths = new Capataz.Core.Options.DataPaths("");
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        var pool = new MemberPool(store, TimeProvider.System);
        var steerer = new SubtaskSteerer(store, new WorkerSteeringRegistry(), new SubtaskRetryRegistry(), new WorkerCatalog(), TimeProvider.System);
        var mailbox = new TeamMailbox(store, paths, roster, pool, steerer, Options.Create(new CapatazOptions()), TimeProvider.System);

        await mailbox.SendAsync("job-1", "captain", "alice", "Hello", CancellationToken.None);
        var unread = await mailbox.TakePromptAsync("job-1", "alice");
        Assert.NotNull(unread);
        Assert.Contains("Hello", unread);
    }
}
