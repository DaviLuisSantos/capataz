using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>An MCP tool call that is not pre-approved waits for the user; every doubt is a refusal.</summary>
public class McpApprovalTests : IClassFixture<McpApprovalTests.Host>
{
    /// <summary>Stands in for the Claude CLI: asks the approval server for one send_mail and answers what it heard.</summary>
    internal sealed class AskingWorker : IWorker
    {
        public string Name => "claude";
        public Func<HttpClient>? Client { get; set; }
        public ConcurrentQueue<WorkerSettings?> Calls { get; } = new();

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls.Enqueue(settings);
            var message = "no approval server";
            if (settings?.McpApproval is { } approval)
            {
                using var client = Client!();
                using var response = await PostAsync(client, approval.Token, SendMail, cancellationToken);
                var rpc = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
                message = rpc.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            return new WorkerResult(0, null, message, false, false, TimeSpan.Zero);
        }
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        internal AskingWorker Worker { get; } = new();
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }

        public Host()
        {
            _root.Settings["Capataz:McpServers:mail:Url"] = "https://mail.test/mcp";
            _root.Settings["Capataz:McpServers:mail:ReadTools:0"] = "list_mail";
            _root.Settings["Capataz:Workers:fake-noop:AnswersInPlace"] = "true";
            Factory = _root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IWorker>(Worker)));
            Client = Factory.CreateClient();
            Worker.Client = () => Factory.CreateClient();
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

    public McpApprovalTests(Host host)
    {
        _host = host;
        _client = host.Client;
        host.Worker.Calls.Clear();
    }

    private static readonly object SendMail = new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "tools/call",
        @params = new
        {
            name = "approve",
            arguments = new { tool_name = "mcp__mail__send_mail", input = new { to = "ana@example.com", body = "Olá" } },
        },
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string? token, object body, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp-approval") { Content = JsonContent.Create(body) };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request, ct);
    }

    private Task<JobState> StartAsync(string[]? workers = null) =>
        _client.CreateJobAsync(new { prompt = "Envie o e-mail", chat = true, mcpServers = new[] { "mail" }, allowedWorkers = workers });

    [Fact]
    public async Task The_call_waits_for_the_user_and_gets_the_answer()
    {
        var created = await StartAsync();
        var job = await _client.WaitForJobAsync(created.Id, j => j.PendingApprovals.Count > 0 || j.IsTerminal);
        var asked = Assert.Single(job.PendingApprovals);
        Assert.Equal(("mail", "send_mail"), (asked.Server, asked.Tool));
        Assert.Contains("ana@example.com", asked.Input);
        Assert.Contains("Olá", asked.Input);

        var decided = await _client.PostAsJsonAsync($"/jobs/{created.Id}/approvals/{asked.ApprovalId}", new { allow = true });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var done = await _client.WaitForJobAsync(created.Id, j => j.IsTerminal);
        Assert.True(done.Status == JobStatus.Completed, done.Reason);
        Assert.Contains("\"behavior\":\"allow\"", done.Answer);
        Assert.Empty(done.PendingApprovals);
    }

    [Fact]
    public async Task A_worker_that_cannot_ask_does_not_get_the_server_and_the_job_says_so()
    {
        var created = await StartAsync(["fake-noop"]);
        var frames = await _client.ReadJobEventsAsync(created.Id);

        Assert.Empty(_host.Worker.Calls);
        var skipped = Assert.Single(frames, f => f.Event == JobEventTypes.McpSkipped)
            .Data.GetProperty("payload").Deserialize<McpSkipped>(CapatazJson.Options)!;
        Assert.Equal("fake-noop", skipped.Worker);
        Assert.Equal(["mail"], skipped.Servers);
    }

    [Fact]
    public async Task Only_the_first_answer_for_the_right_job_counts()
    {
        var store = _host.Factory.Services.GetRequiredService<IEventStore>();
        var broker = new McpApprovalBroker(store, TimeProvider.System);
        var jobId = Guid.NewGuid().ToString("N");
        using var run = broker.Begin(jobId);
        using var input = JsonDocument.Parse("""{"to":"ana@example.com"}""");

        var waiting = broker.RequestAsync(run.Token, "mcp__mail__send_mail", input.RootElement, CancellationToken.None);
        ApprovalRequested? asked = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((asked = (await store.ReadJobAsync(jobId)).FirstOrDefault()?.GetPayload<ApprovalRequested>()) is null)
            await Task.Delay(10, limit.Token);

        Assert.Equal(McpDecideStatus.NotPending, broker.Decide("another-job", asked.ApprovalId, true));
        Assert.Equal(McpDecideStatus.Ok, broker.Decide(jobId, asked.ApprovalId, false));
        Assert.Equal(McpDecideStatus.NotPending, broker.Decide(jobId, asked.ApprovalId, true));
        Assert.False((await waiting).Allow);
    }

    [Fact]
    public async Task An_unknown_token_or_an_input_too_long_to_review_is_refused_without_asking()
    {
        var broker = new McpApprovalBroker(_host.Factory.Services.GetRequiredService<IEventStore>(), TimeProvider.System);
        var run = broker.Begin("job");
        var big = JsonSerializer.SerializeToElement(new { body = new string('x', McpApprovalBroker.MaxInputChars + 1) });
        Assert.False((await broker.RequestAsync(run.Token, "mcp__mail__send_mail", big, CancellationToken.None)).Allow);

        run.Dispose();
        var small = JsonSerializer.SerializeToElement(new { body = "x" });
        Assert.False((await broker.RequestAsync(run.Token, "mcp__mail__send_mail", small, CancellationToken.None)).Allow);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(_client, run.Token, SendMail)).StatusCode);
    }

    [Fact]
    public async Task The_approval_server_speaks_the_mcp_protocol()
    {
        using var run = _host.Factory.Services.GetRequiredService<McpApprovalBroker>().Begin("some-job");
        async Task<JsonElement> AskAsync(object body) =>
            await (await PostAsync(_client, run.Token, body)).Content.ReadFromJsonAsync<JsonElement>();

        var init = await AskAsync(new { jsonrpc = "2.0", id = 0, method = "initialize", @params = new { protocolVersion = "2025-06-18" } });
        Assert.Equal("2025-06-18", init.GetProperty("result").GetProperty("protocolVersion").GetString());
        var tools = await AskAsync(new { jsonrpc = "2.0", id = "a", method = "tools/list" });
        Assert.Equal("a", tools.GetProperty("id").GetString());
        Assert.Equal("approve", tools.GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString());
        var unknown = await AskAsync(new { jsonrpc = "2.0", id = 2, method = "server/discover" });
        Assert.Equal(-32601, unknown.GetProperty("error").GetProperty("code").GetInt32());
    }
}
