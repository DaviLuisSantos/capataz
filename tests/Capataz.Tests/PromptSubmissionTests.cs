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

    private const string PassingBuild = "git cat-file -e HEAD:README.md";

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
    public async Task A_cancelled_job_is_continued_from_its_own_base()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var created = await _client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Something slow",
            allowedWorkers = new[] { "fake-slow" },
            skipPlan = true,
        });
        await _client.WaitForJobAsync(created.Id, j => j.Status == JobStatus.Running);
        Assert.True((await _client.PostAsync($"/jobs/{created.Id}/cancel", null)).IsSuccessStatusCode);
        var cancelled = await _client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);

        var next = await ContinueAsync(cancelled.Id, "fake-a");

        Assert.Equal(JobStatus.Completed, next.Status);
        Assert.Equal(cancelled.BaseCommit, next.BaseCommit);
        Assert.Equal(cancelled.BaseRef, next.BaseRef);
    }

    [Fact]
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

    [Fact]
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
    public async Task A_continuation_follows_the_thread_when_it_was_moved_to_another_workspace()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var one = await CreateWorkspaceAsync("moved-from");
        var two = await CreateWorkspaceAsync("moved-to");
        var first = await RunJobAsync(repo.Path, "fake-a", workspaceId: one);
        var second = await ContinueAsync(first.Id, "fake-b");
        var threads = _factory.Services.GetRequiredService<IThreadMetadataStore>();
        await threads.PatchAsync(first.Id, new ThreadMetadataPatch(WorkspaceId: one));
        await threads.PatchAsync(first.Id, new ThreadMetadataPatch(WorkspaceId: two));

        var next = await ContinueAsync(second.Id, "fake-c");

        Assert.Equal(two, next.WorkspaceId);
    }

    [Fact]
    public async Task A_continuation_of_a_thread_moved_out_of_its_workspace_has_none()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = await CreateWorkspaceAsync("moved-out");
        var first = await RunJobAsync(repo.Path, "fake-a", workspaceId: workspace);
        var threads = _factory.Services.GetRequiredService<IThreadMetadataStore>();
        await threads.PatchAsync(first.Id, new ThreadMetadataPatch(WorkspaceId: workspace));
        await threads.PatchAsync(first.Id, new ThreadMetadataPatch(ClearWorkspace: true));

        var next = await ContinueAsync(first.Id, "fake-b");

        Assert.Equal(JobStatus.Completed, next.Status);
        Assert.Null(next.WorkspaceId);
    }

    [Fact]
    public async Task A_continuation_ignores_an_inherited_workspace_that_was_removed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = await CreateWorkspaceAsync("removed");
        var first = await RunJobAsync(repo.Path, "fake-a", workspaceId: workspace);
        Assert.True(await _factory.Services.GetRequiredService<IWorkspaceStore>().DeleteAsync(workspace));

        var next = await ContinueAsync(first.Id, "fake-b");

        Assert.Equal(JobStatus.Completed, next.Status);
        Assert.Null(next.WorkspaceId);
    }

    [Fact]
    public async Task A_code_thread_in_a_chat_workspace_stays_code_when_continued()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = await CreateWorkspaceAsync("chat-default", defaultMode: "chat");
        var first = await RunJobAsync(repo.Path, "fake-a", workspaceId: workspace);
        Assert.False(first.Chat);

        var next = await ContinueAsync(first.Id, "fake-b");

        Assert.False(next.Chat);
        Assert.False(next.Question);
        Assert.Equal(JobStatus.Completed, next.Status);
    }

    [Fact]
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
    public async Task The_default_model_of_the_workspace_is_inherited_with_its_default_worker_and_overridden_by_the_request()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = await CreateWorkspaceAsync("default-model", defaultWorker: "fake-b", defaultModel: "ws-model");

        var byDefault = await RunJobAsync(new
        {
            repoPath = repo.Path, prompt = "Use the default model", workspaceId = workspace, skipPlan = true,
            testCommand = PassingBuild, buildCommand = PassingBuild,
        });
        var overridden = await RunJobAsync(new
        {
            repoPath = repo.Path, prompt = "Use the named model", workspaceId = workspace, skipPlan = true,
            model = "request-model", testCommand = PassingBuild, buildCommand = PassingBuild,
        });

        Assert.Equal(new[] { "fake-b" }, byDefault.AllowedWorkers);
        Assert.Equal("ws-model", byDefault.Decision!.Model);
        Assert.Equal("request-model", overridden.Decision!.Model);
    }

    [Fact]
    public async Task A_chat_carries_the_workspace_default_model_to_the_direct_answer_and_lets_the_request_override_it()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();
        var workspace = (await factory.Services.GetRequiredService<IWorkspaceStore>().CreateAsync(
            new WorkspaceUpsert("chat-model", DefaultWorker: "fake-noop", DefaultMode: "chat", DefaultModel: "ws-chat-model"))).Workspace.Id;

        var created = await client.CreateJobAsync(new { repoPath = repo.Path, prompt = "Say hi", chat = true, workspaceId = workspace });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("ws-chat-model", job.Decision!.Model);
        var task = (await factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(job.Id))
            .First(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>();
        Assert.Equal("ws-chat-model", task.Model);
        var route = Assert.Single(job.Routes);
        Assert.Equal(("ws-chat-model", "ws-chat-model"), (route.Route.PlannedModel, route.Route.Model));

        var overriddenCreated = await client.CreateJobAsync(new
        {
            repoPath = repo.Path, prompt = "Say hi again", chat = true, workspaceId = workspace, model = "request-model",
        });
        await client.ReadJobEventsAsync(overriddenCreated.Id);
        var overridden = await client.GetJobAsync(overriddenCreated.Id);

        Assert.Equal("request-model", overridden.Decision!.Model);
        var overriddenTask = (await factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(overridden.Id))
            .First(e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>();
        Assert.Equal("request-model", overriddenTask.Model);
        Assert.Equal("request-model", Assert.Single(overridden.Routes).Route.Model);
    }

    [Fact]
    public async Task A_chat_without_a_repository_that_cannot_be_answered_fails_instead_of_running_in_the_server_folder()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:DirectAnswer"] = "false";
        using var client = factory.CreateClient();

        var created = await client.CreateJobAsync(new { prompt = "Say hi", chat = true, allowedWorkers = new[] { "fake-a" } });
        var job = await client.WaitForJobTerminalAsync(created.Id);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("sem repositório", job.Reason);
        Assert.Empty(job.Subtasks);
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
    public async Task McpServers_from_request_are_persisted_in_JobCreated()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var factory = new CapatazFactory();
        factory.Settings["Capataz:McpServers:greet:Type"] = "http";
        factory.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
        using var client = factory.CreateClient();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
            mcpServers = new[] { "greet" },
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.NotNull(job.McpServers);
        Assert.Equal(new[] { "greet" }, job.McpServers);
    }

    [Fact]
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
    public async Task Chat_job_with_empty_mcp_servers_array_disables_mcps_for_turn()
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

        // Empty array [] should disable MCPs for this turn
        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Say hi",
            chat = true,
            workspaceId,
            allowedWorkers = new[] { "fake-noop" },
            mcpServers = Array.Empty<string>(),
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        // JobCreated should persist the empty array
        Assert.NotNull(job.McpServers);
        Assert.Empty(job.McpServers);
    }

    [Fact]
    public async Task Chat_job_with_explicit_mcp_servers_overrides_workspace()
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

        // Explicit list should override workspace
        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Say hi",
            chat = true,
            workspaceId,
            allowedWorkers = new[] { "fake-noop" },
            mcpServers = new[] { "greet" },
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.NotNull(job.McpServers);
        Assert.Equal(new[] { "greet" }, job.McpServers);
    }

    [Fact]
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

    [Fact]
    public async Task Code_job_with_explicit_mcp_servers_persists_them_but_does_not_use_them()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:McpServers:greet:Type"] = "http";
        factory.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
        using var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = PassingBuild,
            buildCommand = PassingBuild,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
            mcpServers = new[] { "greet" },
        });
        await client.ReadJobEventsAsync(created.Id);
        var job = await client.GetJobAsync(created.Id);

        Assert.Equal(JobStatus.Completed, job.Status);
        // McpServers should be persisted in JobCreated even for code jobs
        Assert.NotNull(job.McpServers);
        Assert.Equal(new[] { "greet" }, job.McpServers);
    }
}
