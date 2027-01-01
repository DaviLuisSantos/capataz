using System.Collections.Concurrent;
using Capataz.Core.Approvals;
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

    /// <summary>
    /// Records each run and keeps sessions (a new id each run). It honors the read-only instruction: without it, it writes
    /// a file where it runs.
    /// </summary>
    internal sealed class SessionWorker(string name = "fake-session") : IWorker, ISessionWorker
    {
        private int _runs;

        public string Name => name;

        public bool ResumesSessions => true;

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
            return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false, TimeSpan.Zero,
                SessionId: $"session-{Interlocked.Increment(ref _runs)}");
        }
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }
        internal SessionWorker Worker { get; } = new();
        /// <summary>Stands in for the Claude CLI: only a worker whose tools Capataz can restrict gets MCP servers in a question.</summary>
        internal SessionWorker GatedWorker { get; } = new("claude");
        public CapatazFactory Root => _root;

        public Host()
        {
            _root.Settings["Capataz:Workers:fake-session:AnswersInPlace"] = "true";
            _root.Settings["Capataz:McpServers:greet:Type"] = "http";
            _root.Settings["Capataz:McpServers:greet:Url"] = "https://mcp.example.test/greet";
            // Trusted frees every tool only in a job that changes files; a question gets the read tools alone.
            _root.Settings["Capataz:McpServers:greet:Trusted"] = "true";
            _root.Settings["Capataz:McpServers:greet:ReadTools:0"] = "list_greetings";
            Factory = _root.WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddSingleton<IWorker>(Worker).AddSingleton<IWorker>(GatedWorker)));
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
        host.GatedWorker.Calls.Clear();
    }

    private async Task<JobState> RunJobAsync(object body)
    {
        var created = await _client.CreateJobAsync(body);
        await _client.ReadJobEventsAsync(created.Id);
        return await _client.GetJobAsync(created.Id);
    }

    // The effort is what gives the job a routing decision with the router off.
    private Task<JobState> AskAsync(string? repo, string[]? mcpServers = null, string? workspaceId = null,
        string prompt = "What is in the readme?", string? continuesFrom = null, string worker = "fake-session") => RunJobAsync(new
        {
            repoPath = repo,
            prompt,
            workspaceId,
            continuesFrom,
            mcpServers,
            chat = false,
            question = true,
            allowedWorkers = new[] { worker },
            effort = "low",
        });

    private static async Task<string> GitAsync(TempGitRepo repo, params string[] args) =>
        (await repo.Git.RunCheckedAsync(repo.Path, args)).Trim();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_question_gets_the_mcp_servers_of_the_turn()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var job = await AskAsync(repo.Path, ["greet"], worker: "claude");

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Equal("answer", job.Decision!.Exit);
        var call = Assert.Single(_host.GatedWorker.Calls);
        Assert.False(call.Settings!.ChatMode);
        Assert.EndsWith(WorkerPrompts.ReadOnly, call.Prompt);
        var server = Assert.Single(call.Settings.McpServers!);
        Assert.Equal(("greet", "http", "https://mcp.example.test/greet"), (server.Name, server.Type, server.Url));
        Assert.Equal(["mcp__greet__list_greetings"], McpAccess.PreApproved([server]));
        Assert.Null(call.Settings.McpApproval);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Two_messages_about_a_long_document_of_the_project_still_resume_the_session()
    {
        using var repo = await TempGitRepo.CreateAsync();
        // Longer than Workspaces:MaxContextFileChars, so each message gets the sections it asks about; the one about
        // billing is at the end, outside the beginning a truncation would keep.
        var document = new System.Text.StringBuilder();
        for (var i = 0; i < 40; i++)
            document.Append($"## Estoque {i}\n").Append(string.Concat(Enumerable.Repeat($"O estoque do armazem {i} guarda produtos. ", 12))).Append("\n\n");
        document.Append("## Faturamento\nO faturamento emite boletos. MARCADOR-FATURAMENTO\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "manual.md"), document.ToString());
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "manual"]);
        var workspaces = _host.Factory.Services.GetRequiredService<IWorkspaceStore>();
        var workspaceId = (await workspaces.CreateAsync(new WorkspaceUpsert("manual", RepoPath: repo.Path))).Workspace.Id;
        await workspaces.AddContextItemAsync(workspaceId,
            new WorkspaceContextItemCreate(WorkspaceContextKinds.RepoPath, "Manual", "manual.md", Pinned: true));

        var first = await AskAsync(repo.Path, workspaceId: workspaceId, prompt: "Como funciona o faturamento?");
        var second = await AskAsync(null, workspaceId: workspaceId, prompt: "Quantos produtos cabem no estoque?",
            continuesFrom: first.Id);

        Assert.True(first.Status == JobStatus.Completed, first.Reason);
        Assert.True(second.Status == JobStatus.Completed, second.Reason);
        var calls = _host.Worker.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Contains("MARCADOR-FATURAMENTO", calls[0].Prompt);
        Assert.Equal(first.AnswerSessionId, calls[1].Settings!.ResumeSession);
        Assert.NotNull(calls[1].Settings!.ResumeSession);
    }

    [Fact]
    [Trait("Category", "Slow")]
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
        Assert.Equal("", await GitAsync(repo, "for-each-ref", "refs/capataz", "refs/heads/capataz"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_question_after_a_delivery_reads_the_branch_of_the_session()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var delivered = await RunJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = "exit 0",
            buildCommand = "exit 0",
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_resumed_conversation_gets_the_other_sessions_only_when_they_change()
    {
        const string heading = "## Other sessions of this project";
        using var repo = await TempGitRepo.CreateAsync();
        var store = _host.Factory.Services.GetRequiredService<IEventStore>();

        var first = await AskAsync(repo.Path);
        // Another session answers a question about the same repository.
        await AskAsync(repo.Path, prompt: "Quem usa o frete?");
        var second = await AskAsync(null, prompt: "E agora?", continuesFrom: first.Id);
        var third = await AskAsync(null, prompt: "Mais alguma coisa?", continuesFrom: second.Id);

        Assert.True(third.Status == JobStatus.Completed, third.Reason);
        var calls = _host.Worker.Calls.ToArray();
        Assert.DoesNotContain(heading, calls[0].Prompt);
        // The news does not end the session: it is not part of its key.
        Assert.Equal(first.AnswerSessionId, calls[2].Settings!.ResumeSession);
        Assert.Contains(heading, calls[2].Prompt);
        Assert.Contains("Quem usa o frete?", calls[2].Prompt);
        Assert.Equal(second.AnswerSessionId, calls[3].Settings!.ResumeSession);
        Assert.DoesNotContain(heading, calls[3].Prompt);
        Assert.Contains(await store.ReadJobAsync(third.Id), e => e.Type == JobEventTypes.SessionsInjected);
    }
}
