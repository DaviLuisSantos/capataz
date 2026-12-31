using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>
/// Chat mode: a conversational, read-only run answered directly by a worker — with the prompt built as a neutral
/// chat (no repository framing), with no repository at all, and with the workspace MCP servers catalog resolved
/// into the worker settings.
/// </summary>
public class ChatTests : IClassFixture<ChatTests.Host>
{
    /// <summary>The TestServer has no remote address; requests carrying this header pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nxt();
            });
            next(app);
        };
    }

    /// <summary>A chat answer worker that records what it was given (directory, prompt and settings).</summary>
    internal sealed class RecordingWorker : IWorker
    {
        public string Name => "fake-chat";

        public ConcurrentQueue<(string Directory, string Prompt, WorkerSettings? Settings)> Calls { get; } = new();

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls.Enqueue((workingDirectory, prompt, settings));
            await onProgress(new OutputLine(OutputStream.StdOut,
                """{"type":"item.completed","item":{"type":"agent_message","text":"Hello from chat."}}"""));
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Hello from chat.", false, false, TimeSpan.Zero);
        }
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }
        internal RecordingWorker ChatWorker { get; } = new();
        public CapatazFactory Root => _root;

        public Host()
        {
            // The chat worker only answers; mark it as answering in place (needed for a direct chat answer).
            _root.Settings["Capataz:Workers:fake-chat:AnswersInPlace"] = "true";
            _root.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
            // The MCP catalog the chat resolves the workspace server names against.
            _root.Settings["Capataz:McpServers:greet:Type"] = "http";
            _root.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
            _root.Settings["Capataz:McpServers:greet:Headers:X-Api-Key"] = "k";
            // A test worker cannot ask the user, so it only receives trusted servers.
            _root.Settings["Capataz:McpServers:greet:Trusted"] = "true";
            _root.Settings["Capataz:McpServers:echo:Trusted"] = "true";
            _root.Settings["Capataz:McpServers:echo:Type"] = "stdio";
            _root.Settings["Capataz:McpServers:echo:Command"] = "node";
            _root.Settings["Capataz:McpServers:echo:Args:0"] = "server.js";
            Factory = _root.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(s => s.AddSingleton<IWorker>(ChatWorker));
                b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, LocalStartupFilter>());
            });
            Client = Factory.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
            _root.Dispose();
        }
    }

    private readonly Host _host;
    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public ChatTests(Host host)
    {
        _host = host;
        _factory = host.Root;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private static HttpRequestMessage Local(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Test-Local", "1");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private async Task<(JobState Job, List<SseFrame> Frames)> ChatAsync(object body)
    {
        var created = await _client.CreateJobAsync(body);
        var frames = await _client.ReadJobEventsAsync(created.Id);
        return (await _client.GetJobAsync(created.Id), frames);
    }

    private async Task<(string Id, JsonElement Workspace)> CreateWorkspaceAsync(object body)
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces", body));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var detail = await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);
        var workspace = detail.GetProperty("workspace");
        var id = workspace.GetProperty("id").GetString();
        Assert.NotNull(id);
        return (id, workspace);
    }

    [Fact]
    public void Chat_prompt_is_neutral_and_carries_the_conversation()
    {
        var prompt = SubtaskPrompt.Build(new SubtaskRunRequest(
            "job", new Subtask("s", "t", "p", [], [], "done", "fake-noop"),
            RepoPath: "", JobPrompt: "Say hi", BaseRef: "", BaseCommit: "", Branch: "",
            MergeBranches: [], BuildCommand: null, TimeoutSeconds: 60,
            Question: false, Context: "User: hello\nAssistant: hi", ProjectContext: "Project notes.",
            Chat: true));

        Assert.Contains("Project notes.", prompt);
        Assert.Contains("User: hello", prompt);
        Assert.Contains("Assistant: hi", prompt);
        Assert.Contains("## Message", prompt);
        Assert.Contains("Say hi", prompt);
        // No repository framing and no edit instructions: chat is a direct conversation.
        Assert.DoesNotContain("in this repository", prompt);
        Assert.DoesNotContain("Answer the question below about the code", prompt);
        Assert.DoesNotContain("Edit an existing", prompt);
        Assert.Contains(WorkerStatus.Instruction.Trim(), prompt);
    }

    [Fact]
    public async Task Chat_without_a_repository_is_answered_directly()
    {
        while (_host.ChatWorker.Calls.TryDequeue(out _)) { }

        var (job, frames) = await ChatAsync(new
        {
            prompt = "Say hi",
            chat = true,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.True(job.Question);
        Assert.Equal("Hello from chat.", job.Answer);
        Assert.Equal("", job.RepoPath);
        Assert.Null(job.WorkspaceId);
        Assert.Null(job.Plan);
        Assert.Empty(job.Subtasks);
        Assert.Equal("answer", job.Decision!.Exit);
        Assert.DoesNotContain(frames, f => f.Event is JobEventTypes.PlanRequested or JobEventTypes.PlanCreated
            or EventTypes.WorktreeCreated or EventTypes.ChangesCommitted);
        // No repository: the worker ran in the plain chat folder, in chat mode.
        var call = Assert.Single(_host.ChatWorker.Calls);
        Assert.Equal(Path.Combine(_host.Root.Paths.Root, "chat"), call.Directory);
        Assert.True(call.Settings!.ChatMode);
        Assert.Null(call.Settings.McpServers);
        Assert.Contains("Say hi", call.Prompt);
        Assert.Contains("## Message", call.Prompt);
        Assert.Contains(WorkerStatus.Instruction.Trim(), call.Prompt);
        Assert.DoesNotContain("Answer the question below about the code", call.Prompt);
        Assert.DoesNotContain("in this repository", call.Prompt);
        Assert.DoesNotContain("Answer the question below about the code", call.Prompt);
        // The task was created against the empty repository, with the chat subtask title.
        var taskCreated = Assert.Single(frames, f => f.Event == EventTypes.TaskCreated);
        var created = taskCreated.Data.GetProperty("payload").Deserialize<TaskCreated>(CapatazJson.Options);
        Assert.Equal("", created.RepoPath);
        Assert.Equal("Answer the question", created.Title);
    }

    [Fact]
    public async Task Chat_without_a_repository_is_accepted_but_a_plain_job_is_not()
    {
        // Without chat (and without a workspace defaulting to chat) a missing repository stays an error.
        var rejected = await _client.PostAsJsonAsync("/jobs", new
        {
            prompt = "Say hi",
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var body = await rejected.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);
        Assert.Contains("repoPath", body.GetRawText());

        // And with chat it is accepted.
        var (job, _) = await ChatAsync(new
        {
            prompt = "Say hi",
            chat = true,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("Hello from chat.", job.Answer);
    }

    [Fact]
    public async Task Chat_in_a_repository_answers_in_place_without_a_worktree()
    {
        _host.ChatWorker.Calls.Clear();
        using var repo = await TempGitRepo.CreateAsync();
        var head = repo.InitialCommit;

        var (job, _) = await ChatAsync(new
        {
            repoPath = repo.Path,
            prompt = "Say hi",
            chat = true,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("Hello from chat.", job.Answer);
        Assert.Equal(repo.Path, job.RepoPath);
        var call = Assert.Single(_host.ChatWorker.Calls);
        Assert.NotEqual(repo.Path, call.Directory);
        Assert.True(call.Settings!.NoFiles);
        Assert.Null(job.IntegrationBranch);
        Assert.Equal(head, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim());
        Assert.Equal("", (await repo.Git.RunCheckedAsync(repo.Path, ["status", "--porcelain"])).Trim());
    }

    [Fact]
    public async Task Chat_never_grants_a_trusted_server_to_a_worker_without_tool_isolation()
    {
        while (_host.ChatWorker.Calls.TryDequeue(out _)) { }

        // A chat workspace naming catalog servers; the unknown name is ignored by the catalog lookup.
        var (workspaceId, workspace) = await CreateWorkspaceAsync(new
        {
            name = "chat-mcp",
            defaultMode = "chat",
            mcpServers = new[] { " greet ", "echo", "unknown-name", "greet" },
        });
        // Persisted normalized: trimmed, deduped case-insensitively, order kept (unknown name kept as a name).
        Assert.Equal(["greet", "echo", "unknown-name"],
            workspace.GetProperty("mcpServers").EnumerateArray().Select(e => e.GetString()).ToArray());

        var (job, _) = await ChatAsync(new
        {
            prompt = "Say hi",
            workspaceId,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(workspaceId, job.WorkspaceId);


        var call = Assert.Single(_host.ChatWorker.Calls);
        Assert.Equal(Path.Combine(_host.Root.Paths.Root, "chat"), call.Directory);
        Assert.True(call.Settings!.ChatMode);
        Assert.True(call.Settings.NoFiles);
        Assert.Null(call.Settings.McpServers);
        Assert.Null(call.Settings.McpApproval);
    }


    [Fact]
    public async Task Required_connector_or_web_incompatibility_stops_before_inference()
    {
        _host.ChatWorker.Calls.Clear();
        var (failed, _) = await ChatAsync(new { prompt = "Read", chat = true, mcpServers = new[] { "greet" },
            allowedWorkers = new[] { "fake-chat" } });
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Contains("incompatible", failed.Reason);
        var refused = await _client.PostAsJsonAsync("/jobs", new { prompt = "Search", chat = true,
            webSearch = true, allowedWorkers = new[] { "fake-chat" } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("incompatível", await refused.Content.ReadAsStringAsync());
        Assert.Empty(_host.ChatWorker.Calls);
    }

    [Fact]
    public async Task Chat_via_the_workspace_default_mode_needs_no_chat_flag()
    {
        var (workspaceId, _) = await CreateWorkspaceAsync(new
        {
            name = "chat-default",
            defaultMode = "chat",
        });

        var (job, _) = await ChatAsync(new
        {
            prompt = "Say hi",
            workspaceId,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.True(job.Question);
        Assert.Equal("", job.RepoPath);
        Assert.Equal("Hello from chat.", job.Answer);
    }

    [Fact]
    public async Task Continuing_a_chat_job_in_a_code_workspace_inherits_chat_mode()
    {
        var (workspaceId, _) = await CreateWorkspaceAsync(new
        {
            name = "code-default",
            defaultMode = "code",
        });

        var (first, _) = await ChatAsync(new
        {
            prompt = "First chat turn",
            workspaceId,
            chat = true,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });
        Assert.True(first.Status == JobStatus.Completed, first.Reason);
        Assert.True(first.Chat);

        var (second, _) = await ChatAsync(new
        {
            prompt = "Second chat turn",
            workspaceId,
            continuesFrom = first.Id,
            allowedWorkers = new[] { "fake-chat" },
            effort = "low",
        });
        Assert.True(second.Status == JobStatus.Completed, second.Reason);
        Assert.True(second.Chat);
        Assert.Equal("", second.RepoPath);
        Assert.Equal("Hello from chat.", second.Answer);
    }
}
