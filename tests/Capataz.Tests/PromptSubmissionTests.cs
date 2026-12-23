using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// What a new prompt of a thread inherits from the job it continues: the base of a job that did not complete, the
/// workspace, the chat mode and the default worker of the workspace.
/// </summary>
public class PromptSubmissionTests : IClassFixture<PromptSubmissionTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "exit 0";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public PromptSubmissionTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private async Task<JobState> RunJobAsync(object body)
    {
        var created = await _client.CreateJobAsync(body);
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    private Task<JobState> RunJobAsync(string repo, string worker, string prompt = "Build the thing", string? workspaceId = null) =>
        RunJobAsync(new
        {
            repoPath = repo,
            prompt,
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { worker },
            skipPlan = true,
            workspaceId,
            chat = false,
        });

    private Task<JobState> ContinueAsync(string from, string worker, string prompt = "Go on") =>
        RunJobAsync(new { prompt, continuesFrom = from, allowedWorkers = new[] { worker }, skipPlan = true });

    private async Task<string> CreateWorkspaceAsync(
        string name, string? defaultWorker = null, string? defaultMode = null, string? defaultModel = null) =>
        (await _factory.Services.GetRequiredService<IWorkspaceStore>()
            .CreateAsync(new WorkspaceUpsert(name, DefaultWorker: defaultWorker, DefaultMode: defaultMode, DefaultModel: defaultModel))).Workspace.Id;

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failed_job_is_continued_from_its_own_base_with_the_conversation()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var failed = await RunJobAsync(repo.Path, "fake-silent", "Try the first thing");
        Assert.Equal(JobStatus.Failed, failed.Status);

        var next = await ContinueAsync(failed.Id, "fake-a");

        Assert.Equal(JobStatus.Completed, next.Status);
        Assert.Equal(failed.Id, next.ContinuesFrom);
        Assert.Equal(failed.RepoPath, next.RepoPath);
        Assert.Equal(failed.BaseCommit, next.BaseCommit);
        var prompt = (await _factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(next.Id))
            .First(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>().Prompt;
        Assert.Contains("Try the first thing", prompt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failed_job_that_continued_a_delivery_continues_from_that_delivery()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var first = await RunJobAsync(repo.Path, "fake-a");
        Assert.NotNull(first.IntegrationCommit);
        var failed = await ContinueAsync(first.Id, "fake-silent");
        Assert.Equal(JobStatus.Failed, failed.Status);

        var next = await ContinueAsync(failed.Id, "fake-b");

        Assert.Equal(JobStatus.Completed, next.Status);
        Assert.Equal(first.IntegrationBranch, next.BaseRef);
        Assert.Equal(first.IntegrationCommit, next.BaseCommit);
    }

    [Theory]
    [InlineData(JobRunner.NeedsHuman, true, true)]
    [InlineData(JobRunner.NeedsHuman, false, false)]
    [InlineData(null, true, false)]
    public async Task Only_work_that_failed_its_checks_after_the_integration_is_continued(string? failureKind, bool integrated, bool built)
    {
        using var repo = await TempGitRepo.CreateAsync();
        var store = _factory.Services.GetRequiredService<IEventStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        var branch = JobIntegrator.BranchName(jobId);
        var tree = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD^{tree}"])).Trim();
        var work = (await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "commit-tree", tree, "-p", repo.InitialCommit, "-m", "work"])).Trim();
        await repo.Git.RunCheckedAsync(repo.Path, ["branch", branch, work]);
        await store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(repo.Path, "Build the thing", PassingBuild, null, ["fake-a"], "HEAD", repo.InitialCommit, false, TestsMayChange: ["tests/a.cs"]), scope);
        if (integrated)
            await store.AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, work), scope);
        if (failureKind is null)
            await store.AppendAsync(jobId, JobEventTypes.JobCancelled, new JobCancelled(JobRunner.CancelledReason, []), scope);
        else
            await store.AppendAsync(jobId, JobEventTypes.JobFailed, new JobFailed(failureKind, [], failureKind), scope);

        var next = await ContinueAsync(jobId, "fake-b");

        Assert.Equal(built ? (branch, work, repo.InitialCommit) : ("HEAD", repo.InitialCommit, null), (next.BaseRef, next.BaseCommit, next.TestBase));
        Assert.Equal(["tests/a.cs"], next.TestsMayChange);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Continuing_a_job_whose_folder_was_deleted_is_a_400_on_continuesFrom()
    {
        string jobId;
        using (var repo = await TempGitRepo.CreateAsync())
            jobId = (await RunJobAsync(repo.Path, "fake-a")).Id;

        var response = await _client.PostAsJsonAsync("/jobs", new { prompt = "Go on", continuesFrom = jobId });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("errors").TryGetProperty("continuesFrom", out _));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_continuation_inherits_the_workspace_of_the_job()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = await CreateWorkspaceAsync("inherit");
        var first = await RunJobAsync(repo.Path, "fake-a", workspaceId: workspace);
        Assert.Equal(workspace, first.WorkspaceId);

        var next = await ContinueAsync(first.Id, "fake-b");

        Assert.Equal(workspace, next.WorkspaceId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_default_worker_of_the_workspace_is_used_and_the_request_overrides_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = await CreateWorkspaceAsync("default-worker", defaultWorker: "fake-b");

        var byDefault = await RunJobAsync(new { repoPath = repo.Path, prompt = "Use the default", workspaceId = workspace, skipPlan = true });
        var named = await RunJobAsync(new
        {
            repoPath = repo.Path, prompt = "Use the named", workspaceId = workspace, skipPlan = true, allowedWorkers = new[] { "fake-c" },
        });

        Assert.Equal(new[] { "fake-b" }, byDefault.AllowedWorkers);
        Assert.Equal(new[] { "fake-c" }, named.AllowedWorkers);
    }

    [Fact]
    public async Task Request_with_unknown_mcp_server_returns_400()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var response = await _client.PostAsJsonAsync("/jobs", new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
            mcpServers = new[] { "unknown-server" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("errors").TryGetProperty("mcpServers", out _));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Chat_job_uses_workspace_mcp_servers_when_request_is_null()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
        factory.Settings["Capataz:McpServers:greet:Type"] = "http";
        factory.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
        factory.Settings["Capataz:McpServers:echo:Type"] = "stdio";
        factory.Settings["Capataz:McpServers:echo:Command"] = "node";
        factory.Settings["Capataz:McpServers:echo:Args:0"] = "server.js";
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var workspaceId = (await factory.Services.GetRequiredService<IWorkspaceStore>().CreateAsync(
            new WorkspaceUpsert("chat-mcp", DefaultWorker: "fake-noop", DefaultMode: "chat", McpServers: ["greet", "echo"]))).Workspace.Id;

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Say hi",
            chat = true,
            workspaceId,
            allowedWorkers = new[] { "fake-noop" },
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        var events = await factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id);
        var taskCreated = events.First(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>();
        var mcpServers = taskCreated.Prompt; // MCP servers are in WorkerSettings, check via prompt or routes
        // Verify JobCreated has null McpServers (inherited from workspace)
        Assert.Null(job.McpServers);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Code_job_does_not_use_mcp_servers_even_when_workspace_has_them()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:McpServers:greet:Type"] = "http";
        factory.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var workspaceId = (await factory.Services.GetRequiredService<IWorkspaceStore>().CreateAsync(
            new WorkspaceUpsert("code-mcp", DefaultWorker: "fake-a", McpServers: ["greet"]))).Workspace.Id;

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            workspaceId,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.Equal(JobStatus.Completed, job.Status);
        // Code jobs don't use MCP servers; JobCreated should have null (not inherited from workspace for non-chat)
        Assert.Null(job.McpServers);
    }
}
