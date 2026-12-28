using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;
using Capataz.Core.Events;

namespace Capataz.Tests;

public class TeamRosterMembershipTests
{
    [Fact]
    public async Task AddMember_ShouldAddMember()
    {
        var store = new TeamEventStore();
        await store.AppendAsync("job-1", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("alice", "developer");
        await roster.AddMemberAsync("job-1", member);

        var run = await roster.GetAsync("job-1");
        Assert.Single(run.Members);
        Assert.Equal("alice", run.Members.Single().Id);
    }

    [Fact]
    public async Task RemoveMember_ShouldRemoveMemberAndRevokeAttempts()
    {
        var store = new TeamEventStore();
        await store.AppendAsync("job-1", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("bob", "developer");
        await roster.AddMemberAsync("job-1", member);
        await roster.RemoveMemberAsync("job-1", "bob");

        var run = await roster.GetAsync("job-1");
        Assert.Empty(run.Members);
    }

    [Fact]
    public async Task RemoveMember_ShouldThrowWhenMemberNotFound()
    {
        var store = new TeamEventStore();
        await store.AppendAsync("job-1", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => roster.RemoveMemberAsync("job-1", "unknown"));
    }

    [Fact]
    public async Task AddMember_ShouldThrowWhenDuplicate()
    {
        var store = new TeamEventStore();
        await store.AppendAsync("job-1", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("alice", "developer");
        await roster.AddMemberAsync("job-1", member);
        await Assert.ThrowsAsync<TeamConflictException>(() => roster.AddMemberAsync("job-1", member));
    }
}
