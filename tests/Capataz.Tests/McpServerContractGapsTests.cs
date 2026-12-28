using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class McpServerContractGapsTests
{
    [Fact]
    public async Task CreateJob_schema_allows_omitting_repoPath_and_rejects_when_no_continuesFrom()
    {
        var server = Server(_ => throw new InvalidOperationException("The server must not be called."));

        var list = await SendRawAsync(server, "tools/list", new { });
        var createTool = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(t => McpTools.NameOf(t) == "capataz_create_job");
        var schema = createTool.GetProperty("inputSchema");
        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToList();

        Assert.Equal(["prompt", "question"], required);
        Assert.Contains("continuesFrom", schema.GetProperty("properties").GetProperty("repoPath").GetProperty("description").GetString());

        var missingBoth = await CallRawAsync(server, "capataz_create_job", new { prompt = "p", question = false });
        var missingError = missingBoth.GetProperty("error");
        Assert.Equal(-32602, missingError.GetProperty("code").GetInt32());
        Assert.Equal("Missing required argument 'repoPath'.", missingError.GetProperty("message").GetString());

        var blankRepo = await CallRawAsync(server, "capataz_create_job", new { repoPath = "   ", prompt = "p", question = false });
        var blankError = blankRepo.GetProperty("error");
        Assert.Equal(-32602, blankError.GetProperty("code").GetInt32());
        Assert.Equal("Missing required argument 'repoPath'.", blankError.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CreateJob_without_repoPath_succeeds_with_continuesFrom()
    {
        string? body = null;
        var server = Server(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(FakeCapatazHandler.Job("job-2", JobStatus.Preparing, terminal: false), HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var response = await CallRawAsync(server, "capataz_create_job", new
        {
            prompt = "follow up",
            question = false,
            continuesFrom = "job-1",
        });

        var result = response.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.NotNull(body);
        using var sent = JsonDocument.Parse(body!);
        Assert.Equal("", sent.RootElement.GetProperty("repoPath").GetString());
        Assert.Equal("job-1", sent.RootElement.GetProperty("continuesFrom").GetString());
        Assert.Equal("follow up", sent.RootElement.GetProperty("prompt").GetString());
        Assert.False(sent.RootElement.GetProperty("question").GetBoolean());

        using var returned = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("job-2", returned.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task AmendTask_sends_mcp_source()
    {
        Uri? patchUri = null;
        string? patchBody = null;
        var planned = FakeCapatazHandler.Job("job-1", JobStatus.Planned, terminal: false) with
        {
            Plan = new Plan(
                [new Subtask("T1", "Old title", "Old desc", ["src/a.cs"], [], "Tests pass", "codex", true, null, null)],
                "Summary",
                false),
        };
        var server = Server(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/jobs/job-1")
                return Json(planned);
            if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath == "/jobs/job-1/plan")
            {
                patchUri = req.RequestUri;
                patchBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(planned);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var response = await CallRawAsync(server, "capataz_amend_task", new
        {
            jobId = "job-1",
            subtaskId = "T1",
            title = "New title",
            worker = "claude",
        });

        var result = response.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.NotNull(patchUri);
        Assert.Equal("/jobs/job-1/plan", patchUri!.AbsolutePath);
        Assert.Equal("?source=mcp", patchUri.Query);
        Assert.NotNull(patchBody);
        using var edited = JsonDocument.Parse(patchBody!);
        var subtask = edited.RootElement.GetProperty("subtasks")[0];
        Assert.Equal("T1", subtask.GetProperty("id").GetString());
        Assert.Equal("New title", subtask.GetProperty("title").GetString());
        Assert.Equal("claude", subtask.GetProperty("worker").GetString());
    }

    private static McpServer Server(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(respond)), new StringReader(""), new StringWriter());

    private static async Task<JsonElement> SendRawAsync(McpServer server, string method, object parameters)
    {
        var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        using var doc = JsonDocument.Parse((await server.HandleLineAsync(line, CancellationToken.None))!);
        return doc.RootElement.Clone();
    }

    private static Task<JsonElement> CallRawAsync(McpServer server, string tool, object arguments) =>
        SendRawAsync(server, "tools/call", new { name = tool, arguments });

    private static HttpResponseMessage Json(JobState job, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(job, CapatazJson.Options), Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
