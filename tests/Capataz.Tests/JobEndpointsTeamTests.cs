using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class JobEndpointsTeamTests
{
    private static async Task<(TeamEventStore Store, TeamRoster Roster)> Team()
    {
        var store = new TeamEventStore();
        await store.AppendAsync("job", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        await store.AppendAsync("job", JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([new("task", "Implement feature", "Add behavior", [], [], "Tests pass", "fake")]), [], []));
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        await roster.AddMemberAsync("job", new("author", "developer"));
        return (store, roster);
    }

    [Fact]
    public async Task Stale_attempt_returns_http_conflict()
    {
        var (_, roster) = await Team();
        var old = await roster.ClaimTaskAsync("job", "task", "author");
        await roster.ReassignAsync("job", "task", "captain");
        var result = await JobEndpoints.UpdateTeamTaskAsync("job", "task", new(old, "succeeded"), roster, CancellationToken.None);
        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task Message_endpoint_ignores_body_sender_and_lists_saved_message()
    {
        using var folder = new TempDir();
        var (store, roster) = await Team();
        var options = Options.Create(new CapatazOptions { Swarm = new() { MailboxEnabled = true } });
        var mailbox = Build.TeamMailbox(store, new DataPaths(folder.Path), options, roster: roster);
        var result = await JobEndpoints.SendTeamMessageAsync("job", new("author", "Verify the change", "spoofed"), new DefaultHttpContext(), roster, mailbox, CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("captain", Assert.Single(await mailbox.ListAsync("job", "author")).From);
    }

    [Fact]
    public async Task Team_status_exposes_rounds_coverage_members_and_unread_counts()
    {
        using var folder = new TempDir();
        var (store, roster) = await Team();
        var options = Options.Create(new CapatazOptions());
        var mailbox = Build.TeamMailbox(store, new DataPaths(folder.Path), options, roster: roster);
        var result = await JobEndpoints.TeamStatusAsync("job", store, roster, mailbox, options, CancellationToken.None);
        var value = Assert.IsAssignableFrom<IValueHttpResult>(result).Value;
        var json = JsonSerializer.SerializeToElement(value, CapatazJson.Options);
        foreach (var key in new[] { "teamStatus", "reviewRound", "maxReviewRounds", "verdicts", "coverageMatrix", "members", "unreadMessages" })
            Assert.True(json.TryGetProperty(key, out _), key);
        Assert.Single(json.GetProperty("coverageMatrix").EnumerateArray());
        Assert.Single(json.GetProperty("members").EnumerateArray());
    }
}
