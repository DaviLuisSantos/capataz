using System.Collections.Concurrent;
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

/// <summary>Questions in a session with a folder: they get the MCP servers a chat gets and still change nothing.</summary>
public class QuestionSessionTests : IClassFixture<QuestionSessionTests.Host>
{
    private const string WrittenFile = "written.txt";

    internal sealed record Call(string Prompt, WorkerSettings? Settings, bool SawDelivery);

    /// <summary>Records each run. It honors the read-only instruction: without it, it writes a file where it runs.</summary>
    internal sealed class SessionWorker : IWorker
    {
        public string Name => "fake-session";

        public ConcurrentQueue<Call> Calls { get; } = new();

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls.Enqueue(new Call(prompt, settings, File.Exists(Path.Combine(workingDirectory, "a.txt"))));
            if (!WorkerPrompts.IsReadOnly(prompt))
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, WrittenFile), "changed", cancellationToken);
            await onProgress(new OutputLine(OutputStream.StdOut,
                """{"type":"item.completed","item":{"type":"agent_message","text":"Done."}}"""));
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero);
        }
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }
        internal SessionWorker Worker { get; } = new();
        public CapatazFactory Root => _root;

        public Host()
        {
            _root.Settings["Capataz:Workers:fake-session:AnswersInPlace"] = "true";
            _root.Settings["Capataz:McpServers:greet:Type"] = "http";
            _root.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
            Factory = _root.WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddSingleton<IWorker>(Worker)));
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
    private readonly HttpClient _client;

    public QuestionSessionTests(Host host)
    {
        _host = host;
        _client = host.Client;
        host.Root.Lead.Reset();
        host.Root.ResetWorkers();
        host.Worker.Calls.Clear();
    }

    private async Task<JobState> RunJobAsync(object body)
    {
        var created = await _client.CreateJobAsync(body);
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    // The effort is what gives the job a routing decision with the router off.
    private Task<JobState> AskAsync(string repo, string[]? mcpServers = null, string? workspaceId = null,
        string prompt = "What is in the readme?") => RunJobAsync(new
        {
            repoPath = repo,
            prompt,
            workspaceId,
            mcpServers,
            chat = false,
            question = true,
            allowedWorkers = new[] { "fake-session" },
            effort = "low",
        });

    private async Task<string> CreateWorkspaceAsync(string name) =>
        (await _host.Factory.Services.GetRequiredService<IWorkspaceStore>()
            .CreateAsync(new WorkspaceUpsert(name, McpServers: ["greet"]))).Workspace.Id;

    private static async Task<string> GitAsync(TempGitRepo repo, params string[] args) =>
        (await repo.Git.RunCheckedAsync(repo.Path, args)).Trim();

    [Fact]
    public async Task A_question_gets_the_mcp_servers_of_the_turn()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var job = await AskAsync(repo.Path, ["greet"]);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("answer", job.Decision!.Exit);
        var call = Assert.Single(_host.Worker.Calls);
        Assert.False(call.Settings!.ChatMode);
        Assert.EndsWith(WorkerPrompts.ReadOnly, call.Prompt);
        var server = Assert.Single(call.Settings.McpServers!);
        Assert.Equal(("greet", "http", "https://mcp.example.test/greet"), (server.Name, server.Type, server.Url));
    }

    [Fact]
    public async Task A_question_inherits_the_mcp_servers_of_the_workspace()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var job = await AskAsync(repo.Path, workspaceId: await CreateWorkspaceAsync("question-mcp"));

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        var call = Assert.Single(_host.Worker.Calls);
        Assert.Equal("greet", Assert.Single(call.Settings!.McpServers!).Name);
    }

    [Fact]
    public async Task An_empty_list_turns_the_mcp_servers_off()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var job = await AskAsync(repo.Path, [], await CreateWorkspaceAsync("question-no-mcp"));

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("answer", job.Decision!.Exit);
        var call = Assert.Single(_host.Worker.Calls);
        Assert.Null(call.Settings?.McpServers);
    }

    [Fact]
    public async Task A_task_that_changes_files_gets_no_mcp_servers()
    {
        using var repo = await TempGitRepo.CreateAsync();

        await RunJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Change the readme",
            mcpServers = new[] { "greet" },
            chat = false,
            allowedWorkers = new[] { "fake-session" },
            effort = "low",
            skipPlan = true,
        });

        Assert.NotEmpty(_host.Worker.Calls);
        Assert.All(_host.Worker.Calls, call => Assert.Null(call.Settings?.McpServers));
        Assert.Contains(_host.Worker.Calls, call => !WorkerPrompts.IsReadOnly(call.Prompt));
    }

    [Fact]
    public async Task A_change_asked_as_a_question_leaves_head_and_status_as_they_were()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // Work of the user that is not committed: it must still be there, and alone.
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "draft.txt"), "mine");
        var head = await GitAsync(repo, "rev-parse", "HEAD");
        var status = await GitAsync(repo, "status", "--porcelain", "--untracked-files=all");

        var job = await AskAsync(repo.Path, prompt: "Rewrite the readme and commit it");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Null(job.IntegrationBranch);
        var call = Assert.Single(_host.Worker.Calls);
        Assert.Contains("## Read only", call.Prompt);
        Assert.Contains("Say that nothing was changed", call.Prompt);
        Assert.Contains("\"Alterar\"", call.Prompt);
        Assert.Equal(head, await GitAsync(repo, "rev-parse", "HEAD"));
        Assert.Equal(status, await GitAsync(repo, "status", "--porcelain", "--untracked-files=all"));
        Assert.False(File.Exists(Path.Combine(repo.Path, WrittenFile)));
        Assert.Equal("", await GitAsync(repo, "branch", "--list", "capataz/*"));
    }

    [Fact]
    public async Task A_question_after_a_delivery_reads_the_branch_of_the_session()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var delivered = await RunJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = "git cat-file -e HEAD:README.md",
            buildCommand = "git cat-file -e HEAD:README.md",
            chat = false,
            allowedWorkers = new[] { "fake-a" },
            skipPlan = true,
        });
        Assert.True(delivered.Status == JobStatus.Completed, delivered.Reason);
        Assert.NotNull(delivered.IntegrationBranch);
        // The delivered file is on the branch only; the folder of the user does not have it.
        Assert.False(File.Exists(Path.Combine(repo.Path, "a.txt")));
        _host.Worker.Calls.Clear();

        var job = await RunJobAsync(new
        {
            prompt = "What did you do?",
            continuesFrom = delivered.Id,
            question = true,
            allowedWorkers = new[] { "fake-session" },
            effort = "low",
        });

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal(delivered.IntegrationCommit, job.BaseCommit);
        var call = Assert.Single(_host.Worker.Calls);
        Assert.True(call.SawDelivery);
        Assert.EndsWith(WorkerPrompts.ReadOnly, call.Prompt);
        Assert.False(File.Exists(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal(repo.InitialCommit, await GitAsync(repo, "rev-parse", "HEAD"));
        Assert.Equal("", await GitAsync(repo, "status", "--porcelain"));
    }
}
