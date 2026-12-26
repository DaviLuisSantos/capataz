using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class TeamRosterTests
{
    [Fact]
    public async Task Reassignment_cancels_then_waits_for_the_old_attempt_and_preserves_handoff()
    {
        var store = new TeamEventStore();
        await store.AppendAsync("job", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        await store.AppendAsync("job", JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([new("task", "Implement feature", "Add behavior", [], [], "Tests pass", "fake", Assignee: "author")]), [], []));
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        await roster.AddMemberAsync("job", new("author", "developer"));
        var run = await roster.GetAsync("job");
        var token = await roster.ClaimTaskAsync("job", "task", "author");
        using var stop = new CancellationTokenSource();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = stop.Token.Register(() => cancelled.TrySetResult());
        var prior = new PriorAttempt("fake", "partial-branch", "handoff", ["src/a.cs"]);
        roster.Track(run, "task", token, stop, ended.Task, prior);
        var reassign = roster.ReassignAsync("job", "task", "captain");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(reassign.IsCompleted);
        Assert.False(run.Board.Succeed("task", token));
        ended.SetResult();
        await reassign;
        Assert.Equal(prior, run.TakePrior("task"));
        Assert.Equal("captain", Assert.Single(run.Plan.Subtasks).Assignee);
    }

    [Fact]
    public async Task Removing_member_revokes_claim_and_captain_takeover_preserves_task()
    {
        var store = new TeamEventStore();
        var task = new Subtask("task", "Implement feature", "Add feature behavior", ["src/a.cs"], [], "Tests pass", "fake", Assignee: "author");
        await store.AppendAsync("job", JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        await store.AppendAsync("job", JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([task]), [], []));
        var roster = new TeamRoster(store, Options.Create(new CapatazOptions()), TimeProvider.System);
        await roster.AddMemberAsync("job", new("author", "developer", Worker: "fake"));
        var token = await roster.ClaimTaskAsync("job", "task", "author");
        await roster.ReassignAsync("job", "task", "captain");
        var run = await roster.GetAsync("job");
        Assert.Equal("captain", Assert.Single(run.Plan.Subtasks).Assignee);
        Assert.False(run.Board.Succeed("task", token));
        await roster.ReassignAsync("job", "task", "author");
        var second = await roster.ClaimTaskAsync("job", "task", "author");
        await roster.RemoveMemberAsync("job", "author");
        Assert.Empty(run.Members);
        Assert.True(run.Board.IsPending("task"));
        Assert.False(run.Board.Succeed("task", second));
    }
}

public class MemberPoolTests
{
    [Fact]
    public async Task Idle_member_reuses_session_and_summary_in_next_task()
    {
        var pool = new MemberPool(new TeamEventStore(), TimeProvider.System);
        Assert.Null(await pool.StartAsync("job", "author", "fake"));
        await pool.IdleAsync("job", "author", "fake", "session", "Prior result");
        Assert.Equal("idle", (await pool.GetAsync("job", "author"))!.Status);
        Assert.Equal("session", (await pool.StartAsync("job", "author", "fake"))!.SessionId);
        Assert.Equal("running", (await pool.GetAsync("job", "author"))!.Status);
        Assert.Equal("Prior result", pool.Summary("job", "author"));
    }
}
