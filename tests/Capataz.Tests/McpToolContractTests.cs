using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

/// <summary>What an AI client reads from <c>capataz mcp</c>: short answers that say what to do next, and refusals it can act on.</summary>
public sealed class McpToolContractTests
{
    [Fact]
    public async Task A_job_is_summarized_with_the_unverified_warning_and_comes_whole_on_request()
    {
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Completed) with { Prompt = "a long request", AllowedWorkers = ["codex"] };
        var server = Server(_ => Json(job));

        var summary = Parse(await CallAsync(server, "capataz_get_job", new { jobId = "job-1" }));
        var full = Parse(await CallAsync(server, "capataz_get_job", new { jobId = "job-1", full = true }));

        Assert.True(summary.GetProperty("unverified").GetBoolean());
        Assert.Contains("NOT VERIFIED", summary.GetProperty("nextStep").GetString());
        Assert.Equal("capataz/job-1", summary.GetProperty("integrationBranch").GetString());
        Assert.False(summary.TryGetProperty("prompt", out _));
        Assert.Equal("a long request", full.GetProperty("prompt").GetString());
    }

    [Fact]
    public void Next_step_follows_the_outcome()
    {
        var done = FakeCapatazHandler.Job("job-1", JobStatus.Completed);

        Assert.Contains("capataz_merge_job", McpJobView.NextStep(done with { TestCommand = "dotnet test" }));
        Assert.Contains("question=false", McpJobView.NextStep(done with { Question = true }));
        Assert.Contains("job-2", McpJobView.NextStep(FakeCapatazHandler.Job("job-1", JobStatus.Failed) with { EscalatedTo = "job-2" }));
        Assert.StartsWith("No new job", McpJobView.NextStep(done with { Duplicate = true }));
        Assert.Contains("NOT be verified", McpJobView.NextStep(FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false)));
    }

    [Fact]
    public void An_unfixed_blocking_finding_asks_for_a_continuation_instead_of_a_merge()
    {
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Completed) with { TestCommand = "dotnet test", UnresolvedBlocking = 2 };

        var next = McpJobView.NextStep(job);

        Assert.Contains("continuesFrom: \"job-1\"", next);
        Assert.DoesNotContain("capataz_merge_job", next);
    }

    [Fact]
    public void A_failure_against_the_original_tests_says_so_and_where_a_continuation_starts()
    {
        var failed = FakeCapatazHandler.Job("job-1", JobStatus.Failed) with { IntegrationBranch = "capataz/job-1/integration", LastTestOutput = ["Expected: 2"] };

        Assert.Contains("tests/a.cs", McpJobView.NextStep(failed with { RestoredTests = ["tests/a.cs"] }));
        Assert.Contains("testsMayChange: [\"tests/a.cs\"]", McpJobView.NextStep(failed with { RestoredTests = ["tests/a.cs"] }));
        Assert.DoesNotContain("original version", McpJobView.NextStep(failed));
        Assert.Contains("baseRef: \"capataz/job-1/integration\"", McpJobView.NextStep(failed));
        Assert.Contains("continuesFrom: \"job-1\"", McpJobView.NextStep(failed with { FailureKind = "needs_human", IntegrationCommit = "c1" }));
    }

    [Fact]
    public void A_failed_job_says_why()
    {
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Failed) with { FailureDetail = "no lead with quota left: quota" };

        var view = JsonSerializer.SerializeToElement(McpJobView.Job(job), CapatazJson.Options);

        Assert.Equal("no lead with quota left: quota", view.GetProperty("detail").GetString());
    }

    [Fact]
    public void A_subtask_waiting_for_quota_is_shown_only_while_it_runs()
    {
        var subtask = new SubtaskState
        {
            Id = "s1", Title = "t", Worker = "codex", DependsOn = [],
            Waiting = new SubtaskWait("codex", "quota", null), ContinuesFrom = "claude",
        };
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false) with { Subtasks = [subtask] };

        var view = JsonSerializer.SerializeToElement(McpJobView.Job(job), CapatazJson.Options);
        var done = JsonSerializer.SerializeToElement(
            McpJobView.Job(job with { Subtasks = [subtask with { Status = SubtaskStatus.Failed }] }), CapatazJson.Options);

        Assert.Equal("codex", view.GetProperty("subtasks")[0].GetProperty("waiting").GetProperty("worker").GetString());
        Assert.Equal("claude", view.GetProperty("subtasks")[0].GetProperty("continuesFrom").GetString());
        Assert.Contains("quota of codex", view.GetProperty("nextStep").GetString());
        Assert.False(done.GetProperty("subtasks")[0].TryGetProperty("waiting", out _));
        Assert.DoesNotContain("quota of", done.GetProperty("nextStep").GetString());
    }

    [Fact]
    public void A_pending_question_is_shown_with_how_to_answer_it()
    {
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false) with
        {
            PendingQuestions = [new WorkerQuestionAsked("q1", "s1", "Which port?")],
        };

        var view = JsonSerializer.SerializeToElement(McpJobView.Waited(job, null), CapatazJson.Options);

        Assert.True(view.GetProperty("waitingInput").GetBoolean());
        Assert.Equal("q1", view.GetProperty("pendingQuestions")[0].GetProperty("questionId").GetString());
        Assert.Contains("capataz_reply_question", view.GetProperty("nextStep").GetString());
    }

    [Fact]
    public void Only_code_is_said_to_lack_a_test_command()
    {
        var running = FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false) with { Kind = "motion" };
        var unverified = FakeCapatazHandler.Job("job-1", JobStatus.Completed);

        Assert.DoesNotContain("testCommand", McpJobView.NextStep(running));
        Assert.Equal(McpJobView.VisualUnverifiedNotice, McpJobView.NextStep(unverified with { Kind = "motion" }));
        Assert.Equal(McpJobView.UnverifiedNotice, McpJobView.NextStep(unverified));
        Assert.DoesNotContain("test command", Reports.TextUnverified(unverified with { Kind = "motion" }));
        Assert.Null(Reports.TextUnverified(unverified));
    }

    [Fact]
    public async Task A_wrong_argument_is_refused_before_any_request()
    {
        var server = Server(_ => throw new InvalidOperationException("The server must not be called."));

        var misspelled = await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p", question = false, testComand = "dotnet test" });
        var wrongType = await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p", question = false, skipPlan = "true" });
        var missing = await CallAsync(server, "capataz_create_job", new { repoPath = "r", prompt = "p" });
        var nested = await CallAsync(server, "capataz_create_job", new
        {
            repoPath = "r", prompt = "p", question = false,
            plan = new { subtasks = new[] { new { id = "T1", title = "t", description = "d", dependOn = new[] { "T0" } } } },
        });

        Assert.Contains("Unknown argument 'plan.subtasks[0].dependOn'", TextOf(nested));
        Assert.All([misspelled, wrongType, missing, nested], r => Assert.True(r.GetProperty("isError").GetBoolean()));
        Assert.Contains("Unknown argument 'testComand'", TextOf(misspelled));
        Assert.Contains("'skipPlan' must be of type boolean", TextOf(wrongType));
        Assert.Contains("Missing required argument 'question'", TextOf(missing));
    }

    [Fact]
    public async Task Initialize_sends_instructions_and_every_tool_is_described_and_marked()
    {
        var server = Server(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var init = await SendAsync(server, "initialize", new { protocolVersion = "2025-06-18" });
        var tools = (await SendAsync(server, "tools/list", new { })).GetProperty("tools").EnumerateArray().ToList();

        Assert.Equal("2025-06-18", init.GetProperty("protocolVersion").GetString());
        Assert.Contains("testCommand", init.GetProperty("instructions").GetString());
        static void Described(JsonElement schema, string path)
        {
            foreach (var property in schema.GetProperty("properties").EnumerateObject())
            {
                Assert.True(property.Value.TryGetProperty("description", out _), $"{path}.{property.Name}");
                if (property.Value.TryGetProperty("properties", out _))
                    Described(property.Value, $"{path}.{property.Name}");
                else if (property.Value.TryGetProperty("items", out var items) && items.TryGetProperty("properties", out _))
                    Described(items, $"{path}.{property.Name}");
            }
        }
        foreach (var tool in tools)
            Described(tool.GetProperty("inputSchema"), McpTools.NameOf(tool));
        bool Hint(string name, string hint) =>
            tools.Single(t => McpTools.NameOf(t) == name).GetProperty("annotations").GetProperty(hint).GetBoolean();
        var create = tools.Single(t => McpTools.NameOf(t) == "capataz_create_job").GetProperty("inputSchema").GetProperty("properties");
        Assert.Equal("boolean", create.GetProperty("adoptFolder").GetProperty("type").GetString());
        Assert.True(Hint("capataz_get_job", "readOnlyHint"));
        Assert.True(Hint("capataz_discard_job", "destructiveHint"));
        Assert.True(Hint("capataz_open_pr", "openWorldHint"));
    }

    [Fact]
    public async Task A_job_answer_carries_its_page_next_to_its_files()
    {
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false) with
        {
            Artifacts = [new ArtifactStored("a1", "f.txt", "final", "text/plain", 3, "h", 1)],
        };
        var server = Server(_ => Json(job));

        var summary = Parse(await CallAsync(server, "capataz_get_job", new { jobId = "job-1" }));

        Assert.Equal("http://localhost:5317/#/job/job-1", summary.GetProperty("url").GetString());
        Assert.Equal(["name", "role", "mime", "size", "id"], summary.GetProperty("artifacts")[0].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Open_pr_and_pause_say_who_asked()
    {
        var sources = new List<string>();
        var server = Server(request =>
        {
            sources.Add(request.Headers.GetValues("X-Capataz-Client").Single());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/pr", StringComparison.Ordinal)
                    ? """{"status":"opened","number":7,"url":"https://github.com/o/r/pull/7"}"""
                    : """{"status":"paused"}""", Encoding.UTF8, "application/json"),
            };
        });

        var opened = Parse(await CallAsync(server, "capataz_open_pr", new { jobId = "job-1", draft = true }));
        var paused = Parse(await CallAsync(server, "capataz_pause_job", new { jobId = "job-1" }));

        Assert.Equal(7, opened.GetProperty("number").GetInt32());
        Assert.Equal("paused", paused.GetProperty("status").GetString());
        Assert.Equal(["mcp", "mcp"], sources);
    }

    private static McpServer Server(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new CapatazClient(new Uri("http://localhost:5317/"), new StubHandler(respond)), new StringReader(""), new StringWriter());

    private static async Task<JsonElement> SendAsync(McpServer server, string method, object parameters)
    {
        var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        using var doc = JsonDocument.Parse((await server.HandleLineAsync(line, CancellationToken.None))!);
        return doc.RootElement.GetProperty("result").Clone();
    }

    private static Task<JsonElement> CallAsync(McpServer server, string tool, object arguments) =>
        SendAsync(server, "tools/call", new { name = tool, arguments });

    private static string TextOf(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static JsonElement Parse(JsonElement result) => JsonDocument.Parse(TextOf(result)).RootElement.Clone();

    private static HttpResponseMessage Json(JobState job) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(job, CapatazJson.Options), Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
