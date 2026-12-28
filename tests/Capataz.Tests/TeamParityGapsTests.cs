using System.Net;
using System.Net.Http.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class TeamParityGapsTests
{
    private sealed class BlockingSubtaskRunner(TaskCompletionSource started, TaskCompletionSource release) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, true, null, null);
        }
    }

    private sealed class StubWorkerCatalog(McpSupport support) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => [Get("w")];
        public WorkerEntry Get(string name) => new(name, "", WorkerBilling.Free, false, false, [], [], 1, null, false, false, false, false, Mcp: support);
        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Mailbox_wake_signals_scheduler_team_run()
    {
        using var dir = new TempDir("capataz-wake");
        var store = new TeamEventStore();
        var options = Options.Create(new CapatazOptions
        {
            Swarm = new() { MailboxEnabled = true },
            ContextPacket = new() { Enabled = false },
        });
        var paths = new DataPaths(dir.Path);
        var jobId = "job-wake";
        var job = new JobCreated(dir.Path, "prompt", null, null, ["fake"], "HEAD", "base", false);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated, job);

        var roster = new TeamRoster(store, options, TimeProvider.System);
        var pool = new MemberPool(store, TimeProvider.System);
        var mailbox = Build.TeamMailbox(store, paths, options, roster: roster, pool: pool);
        await roster.AddMemberAsync(jobId, new("worker-a", "developer", Worker: "fake"));
        await roster.AddMemberAsync(jobId, new("idle-b", "reviewer", Worker: "fake"));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Build.JobScheduler(
            new BlockingSubtaskRunner(started, release), store, new FakeRepairEngine(),
            options: options, paths: paths, teams: roster, members: pool, mailbox: mailbox);
        var plan = new Plan([new("A", "Implement A", "Create A", ["a.txt"], [], "done", "fake", Assignee: "worker-a")]);

        var runTask = scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var team = await roster.GetAsync(jobId);
        var signal = team.Changed;
        Assert.False(signal.IsCompleted);

        pool.Wake("other-job", "idle-b");
        Assert.False(signal.IsCompleted);
        Assert.True(pool.IsWoken("other-job", "idle-b"));
        Assert.True(pool.ConsumeWoken("other-job", "idle-b"));
        Assert.False(pool.ConsumeWoken("other-job", "idle-b"));

        pool.Wake(jobId, "idle-b");
        await signal.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(pool.ConsumeWoken(jobId, "idle-b"));
        Assert.False(pool.ConsumeWoken(jobId, "idle-b"));

        await mailbox.SendAsync(jobId, "captain", "idle-b", "Check the latest change", CancellationToken.None);
        Assert.True(pool.ConsumeWoken(jobId, "idle-b"));

        release.TrySetResult();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Succeeded, result.FailureReason);

        team.ResetSignal();
        var afterEnd = team.Changed;
        pool.Wake(jobId, "idle-b");
        Assert.False(afterEnd.IsCompleted);
        Assert.True(pool.ConsumeWoken(jobId, "idle-b"));
    }

    [Fact]
    public async Task AddMember_decrements_parent_max_depth_and_blocks_at_zero()
    {
        var store = new TeamEventStore();
        var jobId = "job-depth";
        await store.AppendAsync(jobId, JobEventTypes.JobCreated, new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", false));
        var options = Options.Create(new CapatazOptions { Swarm = new() { MaxMembers = 10, MemberMaxDepth = 0 } });
        var roster = new TeamRoster(store, options, TimeProvider.System);

        await roster.AddMemberAsync(jobId, new("lead-dev", "developer", MaxDepth: 2));
        var run = await roster.GetAsync(jobId);
        Assert.Equal(2, run.Members.Single(m => m.Id == "lead-dev").MaxDepth);

        var leadContext = new DefaultHttpContext();
        leadContext.Request.Headers["X-Capataz-Member"] = "lead-dev";
        leadContext.Request.Headers["X-Capataz-Member-Token"] = run.TokenFor("lead-dev")!;
        var subResponse = await JobEndpoints.AddTeamMemberAsync(
            jobId, new("sub-dev", "developer", MaxDepth: 5), leadContext, roster, CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(subResponse).StatusCode);
        Assert.Equal(1, run.Members.Single(m => m.Id == "sub-dev").MaxDepth);

        var subContext = new DefaultHttpContext();
        subContext.Request.Headers["X-Capataz-Member"] = "sub-dev";
        subContext.Request.Headers["X-Capataz-Member-Token"] = run.TokenFor("sub-dev")!;
        var leafResponse = await JobEndpoints.AddTeamMemberAsync(
            jobId, new("leaf-dev", "developer"), subContext, roster, CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(leafResponse).StatusCode);
        Assert.Equal(0, run.Members.Single(m => m.Id == "leaf-dev").MaxDepth);

        var directError = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            roster.AddMemberAsync(jobId, new("blocked-direct", "developer"), CancellationToken.None, addedBy: "leaf-dev"));
        Assert.Equal("Member delegation depth exhausted.", directError.Message);

        var leafContext = new DefaultHttpContext();
        leafContext.Request.Headers["X-Capataz-Member"] = "leaf-dev";
        leafContext.Request.Headers["X-Capataz-Member-Token"] = run.TokenFor("leaf-dev")!;
        var blockedResponse = await JobEndpoints.AddTeamMemberAsync(
            jobId, new("blocked-http", "developer"), leafContext, roster, CancellationToken.None);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(blockedResponse).StatusCode);
        Assert.DoesNotContain(run.Members, m => m.Id is "blocked-direct" or "blocked-http");

        var badTokenContext = new DefaultHttpContext();
        badTokenContext.Request.Headers["X-Capataz-Member"] = "lead-dev";
        badTokenContext.Request.Headers["X-Capataz-Member-Token"] = "wrong-token";
        var unauthorizedResponse = await JobEndpoints.AddTeamMemberAsync(
            jobId, new("bad-token-member", "developer"), badTokenContext, roster, CancellationToken.None);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(unauthorizedResponse).StatusCode);
        Assert.DoesNotContain(run.Members, m => m.Id == "bad-token-member");
    }

    [Fact]
    public async Task JobMcp_injects_member_credentials_when_worker_questions_disabled_and_non_code_kind()
    {
        var store = new TeamEventStore();
        var jobId = "job-team-mcp";
        var profile = new TeamProfile("dev", TeamModes.Captain, Members: [new("author", "developer")]);
        var job = new JobCreated(
            "C:/repo", "deliver motion", null, null, ["w"], "main", "abc", false,
            Paired: new("set", "t1", "arm"),
            Kind: JobKinds.Motion,
            Team: profile);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated, job);
        var plan = new Plan([
            new("s1", "Implement s1", "Create s1", ["a.txt"], [], "done", "w", Assignee: "author"),
            new("s2", "Implement s2", "Create s2", ["b.txt"], [], "done", "w", Assignee: null),
        ]);
        await store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []));

        var options = new CapatazOptions { Port = 5432 };
        options.WorkerQuestions.Enabled = false;
        options.WorkerQuestions.InjectCapatazMcp = false;
        var wrapped = Options.Create(options);
        var roster = new TeamRoster(store, wrapped, TimeProvider.System);
        await roster.AddMemberAsync(jobId, new("author", "developer"));
        var reachability = new McpReachability(TimeProvider.System, (_, _, _) => Task.FromResult(true));
        var mcp = new JobMcp(store, wrapped, null!, new StubWorkerCatalog(McpSupport.Gated), reachability,
            new CapatazMcpCommand("capataz", ["mcp"]), roster);

        var assigned = await mcp.ToolsAsync(jobId, "w", "s1", CancellationToken.None);
        var server = Assert.Single(assigned.Mcp.Servers, s => s.Name == McpAccess.CapatazServer);
        var run = await roster.GetAsync(jobId);
        Assert.Equal("stdio", server.Type);
        Assert.True(server.Trusted);
        Assert.Equal(jobId, server.Env!["CAPATAZ_JOB_ID"]);
        Assert.Equal("s1", server.Env["CAPATAZ_SUBTASK_ID"]);
        Assert.Equal("http://127.0.0.1:5432", server.Env["CAPATAZ_URL"]);
        Assert.Equal("author", server.Env["CAPATAZ_MEMBER_ID"]);
        Assert.Equal(run.TokenFor("author"), server.Env["CAPATAZ_MEMBER_TOKEN"]);
        Assert.False(string.IsNullOrWhiteSpace(server.Env["CAPATAZ_MEMBER_TOKEN"]));

        var unassigned = await mcp.ToolsAsync(jobId, "w", "s2", CancellationToken.None);
        Assert.DoesNotContain(unassigned.Mcp.Servers, s => s.Name == McpAccess.CapatazServer);

        var unsupported = new JobMcp(store, wrapped, null!, new StubWorkerCatalog(McpSupport.None), reachability,
            new CapatazMcpCommand("capataz", ["mcp"]), roster);
        var blocked = await unsupported.ToolsAsync(jobId, "w", "s1", CancellationToken.None);
        Assert.DoesNotContain(blocked.Mcp.Servers, s => s.Name == McpAccess.CapatazServer);
    }

    [Fact]
    public async Task EditPlan_endpoint_propagates_source_query_parameter()
    {
        using var factory = new CapatazFactory();
        using var http = factory.CreateClient();
        using var handler = factory.Server.CreateHandler();
        using var client = new CapatazClient(factory.Server.BaseAddress, handler);

        var store = factory.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var original = new Plan([new("A", "Implement A", "Create the A file", ["A.txt"], [], "The A file exists", "fake")]);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated("repo", "prompt", null, null, ["fake"], "HEAD", "base", PlanOnly: true), new EventScope(jobId, null));
        await store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, original, [], []), new EventScope(jobId, null));
        await store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(true, [], []), new EventScope(jobId, null));

        Plan Edited(string model) => original with { Subtasks = [original.Subtasks[0] with { Model = model }] };

        await client.EditPlanAsync(jobId, Edited("m1"), CancellationToken.None, source: "cli");
        await client.EditPlanAsync(jobId, Edited("m2"), CancellationToken.None);

        using (var headerRequest = new HttpRequestMessage(HttpMethod.Patch, $"/jobs/{jobId}/plan")
        {
            Content = JsonContent.Create(Edited("m3"), options: CapatazJson.Options),
        })
        {
            headerRequest.Headers.Add("X-Capataz-Source", "mcp");
            using var headerResponse = await http.SendAsync(headerRequest);
            Assert.Equal(HttpStatusCode.OK, headerResponse.StatusCode);
        }

        await client.EditPlanAsync(jobId, Edited("m4"), CancellationToken.None, source: "team/agent+1");

        using (var precedenceRequest = new HttpRequestMessage(HttpMethod.Patch, $"/jobs/{jobId}/plan?source=query-wins")
        {
            Content = JsonContent.Create(Edited("m5"), options: CapatazJson.Options),
        })
        {
            precedenceRequest.Headers.Add("X-Capataz-Source", "header-loses");
            using var precedenceResponse = await http.SendAsync(precedenceRequest);
            Assert.Equal(HttpStatusCode.OK, precedenceResponse.StatusCode);
        }

        var sources = (await store.ReadJobAsync(jobId))
            .Where(e => e.Type == JobEventTypes.PlanEdited)
            .Select(e => e.GetPayload<PlanEdited>().Source)
            .ToArray();
        Assert.Equal(["cli", "ui", "mcp", "team/agent+1", "query-wins"], sources);
    }
}
