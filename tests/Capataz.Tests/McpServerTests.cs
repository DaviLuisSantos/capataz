using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class McpServerTests
{
    [Fact]
    public async Task Handles_initialize_tools_list_and_tools_call_over_stdio()
    {
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/ui/workers")
                return JsonResponse("""[{"name":"dsh","healthy":true}]""");
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs/job-1/sync-base")
                return JsonResponse("""{"status":"already_up_to_date","baseCommit":"abc","integrationCommit":"def","repaired":false,"reason":"up to date"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var requests = string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"capataz_workers","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"capataz_sync_base","arguments":{"jobId":"job-1"}}}""");

        using var input = new StringReader(requests);
        using var output = new StringWriter();
        var server = new McpServer(client, input, output);

        var exit = await server.RunAsync();
        Assert.Equal(0, exit);

        // Lines are handled concurrently, so they are matched by id, not by position.
        var lines = ResponsesById(output.ToString(), 4);

        using var initDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal("capataz", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        using var listDoc = JsonDocument.Parse(lines[1]);
        var tools = listDoc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("capataz_create_job", tools);
        Assert.Contains("capataz_sync_base", tools);
        Assert.Contains("capataz_workers", tools);

        using var workersDoc = JsonDocument.Parse(lines[2]);
        Assert.Contains("dsh", workersDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        using var syncDoc = JsonDocument.Parse(lines[3]);
        Assert.Contains("already_up_to_date", syncDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    /// <summary>The response lines ordered by their request id (1..count); the count also proves notifications got no answer.</summary>
    private static string[] ResponsesById(string output, int count)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(count, lines.Length);
        return lines.OrderBy(l =>
        {
            using var d = JsonDocument.Parse(l);
            return d.RootElement.GetProperty("id").GetInt32();
        }).ToArray();
    }

    private static async Task<JsonElement> CallAsync(McpServer server, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments },
        });
        var response = await server.HandleLineAsync(request, CancellationToken.None);
        using var doc = JsonDocument.Parse(response!);
        return doc.RootElement.Clone();
    }

    private static string TextOf(JsonElement response) =>
        response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

    [Fact]
    public async Task Lists_the_job_lifecycle_tools()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var response = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", CancellationToken.None);

        using var doc = JsonDocument.Parse(response!);
        var tools = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        var names = tools.Select(t => t.GetProperty("name").GetString()).ToList();
        foreach (var expected in new[] { "capataz_wait_job", "capataz_cancel_job", "capataz_resume_job", "capataz_discard_job", "capataz_execute_plan" })
            Assert.Contains(expected, names);

        var create = tools.Single(t => t.GetProperty("name").GetString() == "capataz_create_job")
            .GetProperty("inputSchema").GetProperty("properties");
        foreach (var field in new[] { "continuesFrom", "race", "reproTest", "model", "effort", "forceClaude" })
            Assert.True(create.TryGetProperty(field, out _), field);
    }

    [Fact]
    public async Task Create_job_forwards_the_new_options()
    {
        string? body = null;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(JobJson("job-2", "preparing", terminal: false), HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var response = await CallAsync(server, "capataz_create_job", new
        {
            repoPath = "r", prompt = "p", question = false, continuesFrom = "job-1", race = 2, reproTest = true, model = "opus", effort = "high", forceClaude = true,
        });

        Assert.False(response.GetProperty("result").GetProperty("isError").GetBoolean());
        using var sent = JsonDocument.Parse(body!);
        var root = sent.RootElement;
        Assert.Equal("job-1", root.GetProperty("continuesFrom").GetString());
        Assert.Equal(2, root.GetProperty("race").GetInt32());
        Assert.True(root.GetProperty("reproTest").GetBoolean());
        Assert.Equal("opus", root.GetProperty("model").GetString());
        Assert.Equal("high", root.GetProperty("effort").GetString());
        Assert.True(root.GetProperty("forceClaude").GetBoolean());
        // Left out: off, as the tool says, and not "whatever the configuration says".
        Assert.False(root.GetProperty("review").GetBoolean());
    }

    [Fact]
    public async Task Create_job_includes_origin_with_mcp_channel_and_client_info()
    {
        string? body = null;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(JobJson("job-1", "preparing", terminal: false), HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter(), environment: _ => null);

        // First send initialize with clientInfo
        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"clientInfo":{"name":"Claude Code","version":"1.0"}}}""", CancellationToken.None);

        // Then create a job
        await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p", question = false });
        var first = body;
        await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p2", question = false });
        using var again = JsonDocument.Parse(body!);
        body = first;

        Assert.NotNull(body);
        using var sent = JsonDocument.Parse(body!);
        var root = sent.RootElement;
        Assert.True(root.TryGetProperty("origin", out var origin), "origin property should be present");
        Assert.Equal("mcp", origin.GetProperty("channel").GetString());
        Assert.Equal("Claude Code", origin.GetProperty("client").GetString());
        // No variable names the session: one id for the whole connection.
        var sessionId = origin.GetProperty("sessionId").GetString();
        Assert.True(Guid.TryParse(sessionId, out _));
        Assert.Equal(sessionId, again.RootElement.GetProperty("origin").GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task Create_job_includes_origin_with_mcp_channel_and_session_id_from_env()
    {
        string? body = null;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(JobJson("job-1", "preparing", terminal: false), HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var variables = new Dictionary<string, string> { ["CLAUDE_CODE_SESSION_ID"] = "test-session-123", ["CODEX_SESSION_ID"] = "other" };
        var server = new McpServer(client, new StringReader(""), new StringWriter(), environment: name => variables.GetValueOrDefault(name));

        // First send initialize with clientInfo
        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"clientInfo":{"name":"Cursor","version":"1.0"}}}""", CancellationToken.None);

        // Then create a job
        await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p", question = false });

        Assert.NotNull(body);
        using var sent = JsonDocument.Parse(body!);
        var root = sent.RootElement;
        Assert.True(root.TryGetProperty("origin", out var origin), "origin property should be present");
        Assert.Equal("mcp", origin.GetProperty("channel").GetString());
        Assert.Equal("Cursor", origin.GetProperty("client").GetString());
        Assert.Equal("test-session-123", origin.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task Create_job_includes_origin_with_mcp_channel_when_no_client_info()
    {
        string? body = null;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(JobJson("job-1", "preparing", terminal: false), HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        // No initialize call, or initialize without clientInfo
        await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p", question = false });

        Assert.NotNull(body);
        using var sent = JsonDocument.Parse(body!);
        var root = sent.RootElement;
        Assert.True(root.TryGetProperty("origin", out var origin), "origin property should be present");
        Assert.Equal("mcp", origin.GetProperty("channel").GetString());
        Assert.Null(origin.GetProperty("client").GetString());
    }

    [Fact]
    public async Task Execute_plan_sends_the_worker_overrides()
    {
        string? body = null;
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs/job-1/execute")
            {
                body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(JobJson("job-1", "running", terminal: false), HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var response = await CallAsync(server, "capataz_execute_plan", new { jobId = "job-1", workers = new { s1 = "codex", s2 = "dsh" } });

        Assert.False(response.GetProperty("result").GetProperty("isError").GetBoolean());
        using var sent = JsonDocument.Parse(body!);
        var workers = sent.RootElement.GetProperty("workers");
        Assert.Equal("codex", workers.GetProperty("s1").GetString());
        Assert.Equal("dsh", workers.GetProperty("s2").GetString());
    }

    [Fact]
    public async Task Cancel_resume_and_discard_call_the_job_endpoints()
    {
        var calls = new List<string>();
        var handler = new StubHandler(req =>
        {
            calls.Add($"{req.Method.Method} {req.RequestUri!.AbsolutePath}");
            return req.RequestUri.AbsolutePath switch
            {
                "/jobs/job-1/cancel" => JsonResponse("""{"id":"job-1","status":"cancelling"}""", HttpStatusCode.Accepted),
                "/jobs/job-1/resume" => JsonResponse(JobJson("job-1", "running", terminal: false), HttpStatusCode.Accepted),
                "/jobs/job-1/discard" => JsonResponse("""{"deleted":["capataz/job-1"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        Assert.Contains("cancelling", TextOf(await CallAsync(server, "capataz_cancel_job", new { jobId = "job-1" })));
        Assert.Contains("job-1", TextOf(await CallAsync(server, "capataz_resume_job", new { jobId = "job-1" })));
        Assert.Contains("capataz/job-1", TextOf(await CallAsync(server, "capataz_discard_job", new { jobId = "job-1" })));
        Assert.Equal(["POST /jobs/job-1/cancel", "POST /jobs/job-1/resume", "POST /jobs/job-1/discard"], calls);
    }

    [Fact]
    public async Task Wait_job_returns_the_terminal_state_once_the_stream_ends()
    {
        var gets = 0;
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/jobs/job-1" && req.Method == HttpMethod.Get)
                return JsonResponse(++gets == 1 ? JobJson("job-1", "running", terminal: false) : JobJson("job-1", "completed", terminal: true));
            if (path == "/jobs/job-1/events")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("id: 1\nevent: job.completed\ndata: {\"type\":\"job.completed\"}\n\n", Encoding.UTF8, "text/event-stream"),
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var response = await CallAsync(server, "capataz_wait_job", new { jobId = "job-1", timeoutSeconds = 30 });

        using var state = JsonDocument.Parse(TextOf(response));
        Assert.True(state.RootElement.GetProperty("isTerminal").GetBoolean());
    }

    [Fact]
    public async Task Merge_sends_the_mcp_client_header()
    {
        string? header = null;
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/jobs/job-1/merge")
            {
                header = req.Headers.TryGetValues("X-Capataz-Client", out var v) ? v.Single() : null;
                return JsonResponse("""{"status":"merged","commit":"abc","reason":null}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), handler);
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        await CallAsync(server, "capataz_merge_job", new { jobId = "job-1" });

        Assert.Equal("mcp", header);
    }

    [Fact]
    public async Task The_mcp_command_starts_the_server_first_when_it_is_down()
    {
        var healthy = false;
        var handler = new StubHandler(req =>
            req.RequestUri!.AbsolutePath == "/health" && healthy
                ? JsonResponse("""{"status":"ok","version":"1","pid":1,"workingSetBytes":1}""")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var launched = 0;
        var stdout = new StringWriter();
        var runner = new CliRunner(stdout, new StringWriter(), handler, _ =>
        {
            launched++;
            healthy = true;
            return Task.FromResult(true);
        })
        {
            Input = new StringReader("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""),
            ServerStartTimeout = TimeSpan.FromSeconds(10),
        };

        var code = await runner.RunAsync(["mcp"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal(1, launched);
        Assert.Contains("\"id\":1", stdout.ToString());
    }

    private const string TwoFileDiff =
        "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -1 +1 @@\n-old\n+new\n"
        + "diff --git a/docs/b.md b/docs/b.md\nnew file mode 100644\n--- /dev/null\n+++ b/docs/b.md\n@@ -0,0 +1,2 @@\n+one\n+two\n";

    [Fact]
    public async Task A_batch_creates_one_job_per_item()
    {
        var posts = 0;
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
            req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jobs"
                ? JsonResponse(JobJson($"job-{++posts}", "preparing", terminal: false), HttpStatusCode.Accepted)
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var response = await CallAsync(server, "capataz_create_batch", new
        {
            jobs = new object[]
            {
                new { repoPath = "r", prompt = "one", question = false },
                new { repoPath = "r", prompt = "two" },
                new { repoPath = "r", prompt = "three", question = false },
            },
        });

        using var result = JsonDocument.Parse(TextOf(response));
        var jobs = result.RootElement.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Equal(3, jobs.Count);
        Assert.Equal("job-1", jobs[0].GetProperty("jobId").GetString());
        Assert.False(jobs[0].GetProperty("duplicate").GetBoolean());
        Assert.Contains("question", jobs[1].GetProperty("error").GetString());
        Assert.Equal("job-2", jobs[2].GetProperty("jobId").GetString());
        Assert.Equal(2, posts);
    }

    [Fact]
    public async Task Wait_all_returns_the_stat_and_not_the_diff()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
            req.RequestUri!.AbsolutePath switch
            {
                "/jobs/job-1" => JsonResponse(JobJson("job-1", "completed", terminal: true)),
                "/jobs/job-2" => JsonResponse(JobJson("job-2", "completed", terminal: true)),
                "/jobs/job-1/diff" or "/jobs/job-2/diff" => JsonResponse(TwoFileDiff),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var text = TextOf(await CallAsync(server, "capataz_wait_all", new { jobIds = new[] { "job-1", "job-2" } }));

        Assert.DoesNotContain("diff --git", text);
        using var result = JsonDocument.Parse(text);
        var jobs = result.RootElement.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Equal(2, jobs.Count);
        Assert.Contains("src/a.cs | +1 -1", jobs[0].GetProperty("stat").GetString());
        Assert.Contains("docs/b.md | +2 -0", jobs[0].GetProperty("stat").GetString());
        Assert.True(jobs[1].GetProperty("isTerminal").GetBoolean());
        Assert.NotNull(jobs[1].GetProperty("nextStep").GetString());
    }

    [Fact]
    public async Task Wait_any_returns_when_the_first_job_ends()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new HangingEventsHandler(req =>
            req.RequestUri!.AbsolutePath switch
            {
                "/jobs/job-1" => JsonResponse(JobJson("job-1", "completed", terminal: true)),
                "/jobs/job-2" => JsonResponse(JobJson("job-2", "running", terminal: false)),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var response = await CallAsync(server, "capataz_wait_all", new { jobIds = new[] { "job-2", "job-1" }, any = true, timeoutSeconds = 3600 })
            .WaitAsync(TimeSpan.FromSeconds(30));

        using var result = JsonDocument.Parse(TextOf(response));
        var jobs = result.RootElement.GetProperty("jobs").EnumerateArray().ToList();
        Assert.False(jobs[0].GetProperty("isTerminal").GetBoolean());
        Assert.True(jobs[1].GetProperty("isTerminal").GetBoolean());
    }

    [Fact]
    public async Task Diff_with_stat_returns_only_the_summary()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
            req.RequestUri!.AbsolutePath == "/jobs/job-1/diff" ? JsonResponse(TwoFileDiff) : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var stat = TextOf(await CallAsync(server, "capataz_diff_job", new { jobId = "job-1", stat = true }));
        var one = TextOf(await CallAsync(server, "capataz_diff_job", new { jobId = "job-1", files = new[] { "docs" } }));

        Assert.DoesNotContain("@@", stat);
        Assert.Contains("2 file(s) changed, 3 insertion(s)(+), 1 deletion(s)(-)", stat);
        Assert.StartsWith("diff --git a/docs/b.md", one);
        Assert.DoesNotContain("src/a.cs", one);
    }

    [Fact]
    public async Task Wait_job_brings_the_stat_of_the_branch_unless_told_not_to()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
            req.RequestUri!.AbsolutePath switch
            {
                "/jobs/job-1" => JsonResponse(JobJson("job-1", "completed", terminal: true)),
                "/jobs/job-1/diff" => JsonResponse(TwoFileDiff),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        using var with = JsonDocument.Parse(TextOf(await CallAsync(server, "capataz_wait_job", new { jobId = "job-1" })));
        using var without = JsonDocument.Parse(TextOf(await CallAsync(server, "capataz_wait_job", new { jobId = "job-1", includeStat = false })));

        Assert.Contains("src/a.cs | +1 -1", with.RootElement.GetProperty("stat").GetString());
        Assert.False(without.RootElement.TryGetProperty("stat", out _));
    }

    [Fact]
    public async Task A_cancelled_call_gets_no_response()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new HangingEventsHandler(req =>
            req.RequestUri!.AbsolutePath == "/jobs/job-1"
                ? JsonResponse(JobJson("job-1", "running", terminal: false))
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var input = new StringReader(string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"capataz_wait_job","arguments":{"jobId":"job-1","timeoutSeconds":3600}}}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}"""));
        using var output = new StringWriter();

        await new McpServer(client, input, output).RunAsync().WaitAsync(TimeSpan.FromSeconds(30));

        using var only = JsonDocument.Parse(ResponsesById(output.ToString(), 1)[0]);
        Assert.Equal(2, only.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task A_wait_with_a_progress_token_reports_the_heartbeat_and_the_milestones()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gets = 0;
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new AsyncHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/jobs/job-1")
                return JsonResponse(++gets == 1 ? JobJson("job-1", "running", terminal: false) : JobJson("job-1", "completed", terminal: true));
            if (req.RequestUri.AbsolutePath != "/jobs/job-1/events")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            await release.Task.WaitAsync(ct);
            return FakeCapatazHandler.Sse(("1", "subtask.scheduled", new { }), ("2", "job.completed", new { }));
        }));
        var time = new ManualTime();
        var output = new StringWriter();
        var server = new McpServer(client, new StringReader(""), output, time: time);

        var call = server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"capataz_wait_job","arguments":{"jobId":"job-1","includeStat":false},"_meta":{"progressToken":"t1"}}}""",
            CancellationToken.None);
        var tick = await time.Timer.Task.WaitAsync(TimeSpan.FromSeconds(30));
        tick();
        release.SetResult();
        Assert.NotNull(await call.WaitAsync(TimeSpan.FromSeconds(30)));
        var written = output.ToString();
        tick();

        Assert.Equal(written, output.ToString()); // Nothing after the response.
        var sent = written.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("params")).ToList();
        Assert.All(sent, p => Assert.Equal("t1", p.GetProperty("progressToken").GetString()));
        Assert.Equal([1, 2], sent.Select(p => p.GetProperty("progress").GetInt32()));
        Assert.Contains("15 s", sent[0].GetProperty("message").GetString());
        Assert.Contains("subtask scheduled", sent[1].GetProperty("message").GetString());
    }

    [Fact]
    public async Task An_approval_ends_the_wait_only_once()
    {
        var waiting = FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false) with
        {
            PendingApprovals = [new ApprovalRequested("a1", "server", "tool", "{}")],
        };
        var gets = 0;
        var streams = 0;
        var secondStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new AsyncHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/jobs/job-1")
                return Task.FromResult(JsonResponse(++gets == 1
                    ? JobJson("job-1", "running", terminal: false)
                    : JsonSerializer.Serialize(waiting, CapatazJson.Options)));
            if (req.RequestUri.AbsolutePath == "/jobs/job-1/activity")
                return Task.FromResult(JsonResponse(ActivityJson));
            if (++streams == 2)
                secondStream.SetResult();
            // The frame, then a stream that stays open: only the approval can end the first wait.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new OpenStream("id: 1\nevent: approval.requested\ndata: {}\n\n")),
            });
        }));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        var first = await CallAsync(server, "capataz_wait_job", new { jobId = "job-1", timeoutSeconds = 3600 }).WaitAsync(TimeSpan.FromSeconds(30));
        var second = server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"capataz_wait_job","arguments":{"jobId":"job-1","timeoutSeconds":3600}}}""",
            CancellationToken.None);
        await secondStream.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(second.IsCompleted);
        await server.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":8}}""", CancellationToken.None);

        Assert.Contains("pendingApprovals", TextOf(first));
        using var state = JsonDocument.Parse(TextOf(first));
        Assert.Equal("src/c.cs", state.RootElement.GetProperty("lastActivity").GetProperty("target").GetString());
        Assert.Null(await second.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private static string ActivityJson => JsonSerializer.Serialize(
        new JobActivity(false, false, 3,
        [
            Call(1, "T1", "src/a.cs"), Call(2, "T2", "src/b.cs"), Call(3, "T1", "src/c.cs"),
        ]),
        CapatazJson.Options);

    private static ToolCall Call(long seq, string subtaskId, string target) => new(
        $"k{seq}", seq, "task-1", subtaskId, ToolCallSource.Worker, "codex", ToolCallKind.Edit, "apply_patch", target,
        null, null, ToolCallState.Ok, DateTimeOffset.UnixEpoch, DurationMs: 5);

    [Fact]
    public async Task Create_job_maps_the_caller_fields_and_plan()
    {
        var bodies = new List<string>();
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse(JobJson("job-1", "preparing", terminal: false), HttpStatusCode.Accepted);
        }));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        await CallAsync(server, "capataz_create_job", new
        {
            repoPath = "r", prompt = "p", question = false, skipPlan = true, includeUncommitted = true, escalateOnFailure = true,
            files = new[] { "src/a.cs" }, contextFiles = new[] { "docs/a.md" }, decisions = new[] { "keep the API" }, acceptance = "tests pass",
        });
        await CallAsync(server, "capataz_create_job", new
        {
            repoPath = "r", prompt = "p", question = false,
            plan = new
            {
                summary = "two steps",
                subtasks = new object[]
                {
                    new { id = "T1", title = "one", description = "first", files = new[] { "src/a.cs" } },
                    new { id = "T2", title = "two", description = "second", dependsOn = new[] { "T1" }, worker = "codex", verifyAlone = false },
                },
            },
        });

        using var loose = JsonDocument.Parse(bodies[0]);
        var root = loose.RootElement;
        Assert.True(root.GetProperty("includeUncommitted").GetBoolean());
        Assert.True(root.GetProperty("escalateOnFailure").GetBoolean());
        Assert.Equal("src/a.cs", root.GetProperty("files")[0].GetString());
        Assert.Equal("docs/a.md", root.GetProperty("contextFiles")[0].GetString());
        Assert.Equal("keep the API", root.GetProperty("decisions")[0].GetString());
        Assert.Equal("tests pass", root.GetProperty("acceptance").GetString());
        using var planned = JsonDocument.Parse(bodies[1]);
        var plan = planned.RootElement.GetProperty("plan");
        Assert.Equal("two steps", plan.GetProperty("summary").GetString());
        var second = plan.GetProperty("subtasks")[1];
        Assert.Equal("T1", second.GetProperty("dependsOn")[0].GetString());
        Assert.Equal("codex", second.GetProperty("worker").GetString());
        Assert.False(second.GetProperty("verifyAlone").GetBoolean());
    }

    [Fact]
    public async Task Job_activity_is_filtered_and_compact()
    {
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
            req.RequestUri!.AbsolutePath == "/jobs/job-1/activity" ? JsonResponse(ActivityJson) : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var server = new McpServer(client, new StringReader(""), new StringWriter());

        using var result = JsonDocument.Parse(TextOf(await CallAsync(server, "capataz_job_activity",
            new { jobId = "job-1", subtaskId = "T1", sinceSeq = 1, limit = 5 })));

        var only = Assert.Single(result.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(3, only.GetProperty("seq").GetInt64());
        Assert.Equal("ok", only.GetProperty("state").GetString());
        Assert.False(only.TryGetProperty("id", out _));
        Assert.Equal(3, result.RootElement.GetProperty("lastSeq").GetInt64());
    }

    [Fact]
    public async Task Job_artifacts_are_listed_read_and_saved_without_overwriting()
    {
        var list = JsonSerializer.Serialize(
            new[]
            {
                new ArtifactInfo("a1", "out/report.md", "final", "application/octet-stream", 7, 1),
                new ArtifactInfo("a2", "out/chart.png", "final", "image/png", 4, 1),
            },
            CapatazJson.Options);
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
            req.RequestUri!.AbsolutePath switch
            {
                "/jobs/job-1/artifacts" => JsonResponse(list),
                "/artifacts/a1" => JsonResponse("# hello"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }));
        var server = new McpServer(client, new StringReader(""), new StringWriter());
        var folder = Directory.CreateTempSubdirectory("capataz-mcp-").FullName;
        try
        {
            var target = Path.Combine(folder, "report.md");
            async Task<string> Text(object arguments) => TextOf(await CallAsync(server, "capataz_job_artifacts", arguments));

            Assert.Contains("out/chart.png", await Text(new { jobId = "job-1" }));
            Assert.Equal("# hello", await Text(new { jobId = "job-1", artifactId = "a1" }));
            Assert.Contains("saveTo", await Text(new { jobId = "job-1", artifactId = "a2" }));
            Assert.Contains("no artifact 'zz'", await Text(new { jobId = "job-1", artifactId = "zz" }));
            await Text(new { jobId = "job-1", artifactId = "a1", saveTo = target });
            Assert.Equal("# hello", await File.ReadAllTextAsync(target));
            await File.WriteAllTextAsync(target, "mine");
            Assert.Contains("already exists", await Text(new { jobId = "job-1", artifactId = "a1", saveTo = target }));
            Assert.Equal("mine", await File.ReadAllTextAsync(target));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_worker_question_takes_its_ids_from_the_environment_and_always_gets_a_text()
    {
        var paths = new List<string>();
        using var client = new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(req =>
        {
            paths.Add(req.RequestUri!.AbsolutePath);
            return paths.Count == 1
                ? JsonResponse("""{"status":"noCaller","detail":"Nobody would answer this job."}""")
                : JsonResponse("""{"title":"Job finished."}""", HttpStatusCode.Conflict);
        }));
        var variables = new Dictionary<string, string> { ["CAPATAZ_JOB_ID"] = "job-1", ["CAPATAZ_SUBTASK_ID"] = "s1" };
        var server = new McpServer(client, new StringReader(""), new StringWriter(), _ => Task.FromResult(true),
            environment: name => variables.GetValueOrDefault(name));

        var nobody = await CallAsync(server, "capataz_ask_caller", new { question = "Which port?" });
        var finished = await CallAsync(server, "capataz_ask_caller", new { question = "Which port?" });

        Assert.Equal("Nobody would answer this job.", TextOf(nobody));
        Assert.False(finished.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("most reasonable assumption", TextOf(finished));
        Assert.All(paths, p => Assert.Equal("/jobs/job-1/subtasks/s1/question", p));
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    /// <summary>A clock whose only timer fires when the test says.</summary>
    private sealed class ManualTime : TimeProvider
    {
        public TaskCompletionSource<Action> Timer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer.TrySetResult(() => callback(state));
            return new Idle();
        }

        private sealed class Idle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Gives its text, then stays open until the read is cancelled.</summary>
    private sealed class OpenStream(string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class HangingEventsHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                return fn(request);
            // The job never ends: only a cancelled wait leaves this request.
            var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() => never.TrySetCanceled(cancellationToken));
            return await never.Task;
        }
    }

    private static string JobJson(string id, string status, bool terminal) =>
        JsonSerializer.Serialize(FakeCapatazHandler.Job(id, status switch
        {
            "completed" => JobStatus.Completed,
            "preparing" => JobStatus.Preparing,
            _ => JobStatus.Running,
        }, terminal), CapatazJson.Options);

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
