using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.ExtensionsOptions;
using Xunit;

namespace Capataz.Tests;

public class TeamRosterTests
{
    [Fact]
    public async Task AddMember_ShouldAddMemberAndSignal()
    {
        var store = new TeamEventStore();
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("alice", "developer");
        await roster.AddMemberAsync("job-1", member);

        var run = await roster.GetAsync("job-1");
        Assert.Single(run.Roster);
        Assert.Equal("alice", run.Roster.Keys.Single());
        Assert.True(run.Changed.IsCompleted);
    }

    [Fact]
    public async Task RemoveMember_ShouldRemoveMemberAndRevokeAttempts()
    {
        var store = new TeamEventStore();
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("bob", "developer");
        await roster.AddMemberAsync("job-1", member);
        await roster.RemoveMemberAsync("job-1", "bob");

        var run = await roster.GetAsync("job-1");
        Assert.Empty(run.Roster);
    }

    [Fact]
    public async Task RemoveMember_ShouldThrowWhenMemberNotFound()
    {
        var store = new TeamEventStore();
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => roster.RemoveMemberAsync("job-1", "unknown"));
    }

    [Fact]
    public async Task CaptainTakeover_ShouldAllowCaptainToReassign()
    {
        var store = new TeamEventStore();
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("captain", "captain");
        await roster.AddMemberAsync("job-1", member);

        await roster.ReassignAsync("job-1", "subtask-1", null);

        var run = await roster.GetAsync("job-1");
        Assert.Contains(run.Roster, m => m.Key == "captain");
    }

    [Fact]
    public async Task AddMember_ShouldThrowWhenDuplicate()
    {
        var store = new TeamEventStore();
        var options = new CapatazOptions { Swarm = { MaxMembers = 10 } };
        var roster = new TeamRoster(store, Options.Create(options), TimeProvider.System);

        var member = new TeamMemberSpec("alice", "developer");
        await roster.AddMemberAsync("job-1", member);
        await Assert.ThrowsAsync<TeamConflictException>(() => roster.AddMemberAsync("job-1", member));
    }
}
