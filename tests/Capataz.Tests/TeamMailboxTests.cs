using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class TeamMailboxTests
{
    [Fact]
    public async Task Sender_is_authenticated_and_unread_messages_survive_reconstruction()
    {
        using var directory = new TempDir();
        var store = new TeamEventStore();
        var options = Options.Create(new CapatazOptions { Swarm = new() { MailboxEnabled = true } });
        await store.AppendAsync("job", JobEventTypes.JobCreated, new JobCreated(directory.Path, "prompt", null, null, ["fake"], "HEAD", "base", false));
        var roster = new TeamRoster(store, options, TimeProvider.System);
        await roster.AddMemberAsync("job", new("author", "developer"));
        var paths = new DataPaths(directory.Path);
        var mailbox = Build.TeamMailbox(store, paths, options, roster: roster);
        var message = await mailbox.SendAsync("job", "captain", "author", "Please verify the change", CancellationToken.None);
        Assert.Equal("captain", message.From);
        Assert.Equal(1, await mailbox.UnreadAsync("job", "author"));
        Assert.True(File.Exists(Path.Combine(paths.Root, "jobs", "job", "inbox", "author.jsonl")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => mailbox.SendAsync("job", "spoofed", "author", "text", CancellationToken.None));
        var reconstructed = Build.TeamMailbox(store, paths, options, roster: roster);
        Assert.Equal(1, await reconstructed.UnreadAsync("job", "author"));
        await reconstructed.MarkReadAsync("job", message.Id, "author");
        Assert.Equal(0, await mailbox.UnreadAsync("job", "author"));
    }

    [Fact]
    public async Task Disabled_mailbox_refuses_delivery()
    {
        using var directory = new TempDir();
        var mailbox = Build.TeamMailbox(new TeamEventStore(), new DataPaths(directory.Path));
        await Assert.ThrowsAsync<TeamConflictException>(() => mailbox.SendAsync("job", "captain", "author", "text", CancellationToken.None));
    }
}
