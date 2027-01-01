using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>An in-memory server: routes are matched on "METHOD path" and every request is recorded.</summary>
public sealed class FakeCapatazHandler : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];
    public List<(HttpMethod Method, string Path, string Body)> RequestsWithQuery { get; } = [];
    public Dictionary<string, Func<string, HttpResponseMessage>> Routes { get; } = [];

    public string? BodyOf(string method, string path) =>
        Requests.LastOrDefault(r => r.Method.Method == method && r.Path == path).Body;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var pathOnly = uri.AbsolutePath.TrimStart('/');
        var pathAndQuery = pathOnly + (string.IsNullOrEmpty(uri.Query) ? "" : uri.Query);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, pathOnly, body));
        RequestsWithQuery.Add((request.Method, pathAndQuery, body));
        // Match exact path+query first, then path prefix (for routes registered without query)
        var key = $"{request.Method.Method} {pathAndQuery}";
        if (Routes.TryGetValue(key, out var route))
            return route(body);
        var prefixKey = $"{request.Method.Method} {pathOnly}";
        if (Routes.TryGetValue(prefixKey, out var prefixRoute))
            return prefixRoute(body);
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value, CapatazJson.Options), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Sse(params (string Id, string Event, object Payload)[] frames)
    {
        var sb = new StringBuilder();
        foreach (var (id, ev, payload) in frames)
        {
            sb.Append($"id: {id}\nevent: {ev}\n");
            sb.Append("data: ").Append(JsonSerializer.Serialize(new { type = ev, id = long.Parse(id), payload }, CapatazJson.Options)).Append("\n\n");
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    public static JobState Job(string id, JobStatus status, bool terminal = true, bool planOnly = false) => new()
    {
        Id = id,
        Status = status,
        RepoPath = "repo",
        Prompt = "p",
        AllowedWorkers = [],
        BaseRef = "HEAD",
        BaseCommit = "abc",
        PlanOnly = planOnly,
        Tokens = new TokenUsage(0, 0, 0, 0, 0),
        IsTerminal = terminal,
        IntegrationBranch = status == JobStatus.Completed ? "capataz/job-1" : null,
        SuggestedMergeCommand = status == JobStatus.Completed ? "git merge capataz/job-1" : null,
        Reason = status == JobStatus.Failed ? "tests failed" : null,
    };
}

public class CliRunExitCodeTests : IAsyncLifetime
{
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _repo.Dispose();
        return Task.CompletedTask;
    }

    private (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Setup(
        JobStatus finalStatus, bool planOnly = false, Func<CancellationToken, Task<bool>>? launcher = null, bool healthy = true)
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => healthy
            ? FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 })
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Planning, terminal: false, planOnly: planOnly), HttpStatusCode.Accepted);
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-1", finalStatus, planOnly: planOnly));
        server.Routes["GET jobs/job-1/events"] = _ => FakeCapatazHandler.Sse(
            ("1", "job.created", new { baseRef = "HEAD" }),
            ("2", "plan.requested", new { attempt = 1 }),
            ("3", finalStatus == JobStatus.Failed ? "job.failed" : "job.completed", new { planOnly, reason = "tests failed" }));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, server, launcher)
        {
            WorkingDirectory = _repo.Path,
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
            ServerStartTimeout = TimeSpan.FromSeconds(10),
        };
        return (runner, server, stdout, stderr);
    }

    [Theory]
    [InlineData(JobStatus.Completed, 0)]
    [InlineData(JobStatus.Failed, 1)]
    [InlineData(JobStatus.Cancelled, 1)]
    public async Task Exit_code_follows_the_final_job_status(JobStatus status, int expected)
    {
        var (runner, _, stdout, _) = Setup(status);

        var code = await runner.RunAsync(["run", "do it", "--test", "true"], CancellationToken.None);

        Assert.Equal(expected, code);
        Assert.Contains($"Job job-1: {Reports.StatusName(status)}", stdout.ToString());
    }

    [Fact]
    public async Task Completed_run_prints_the_merge_command_and_cost_by_role()
    {
        var (runner, _, stdout, _) = Setup(JobStatus.Completed);

        await runner.RunAsync(["run", "do it"], CancellationToken.None);

        var text = stdout.ToString();
        Assert.Contains("git merge capataz/job-1", text);
        Assert.Contains("cost: lead", text);
        Assert.Contains("duration:", text);
        Assert.Contains("lead: planning (attempt 1)", text);
    }

    [Theory]
    [InlineData("run", "do it", "--workspace", "w1")]
    [InlineData("run", "do it", "--workspace", "w1", "--continue", "job-0")]
    public async Task The_workspace_reaches_the_request_and_a_chat_one_does_not_turn_the_run_into_a_chat(params string[] args)
    {
        var (runner, server, _, _) = Setup(JobStatus.Completed);
        server.Routes["GET workspaces/w1"] = _ => FakeCapatazHandler.Json(new
        {
            workspace = new { id = "w1", name = "Oficina", memoryMode = "default", defaultMode = "chat" },
            contextItems = Array.Empty<object>(),
        });

        Assert.Equal(0, await runner.RunAsync(args, CancellationToken.None));

        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        Assert.Equal("w1", body.RootElement.GetProperty("workspaceId").GetString());
        // The job it continues may be a chat.
        var chat = body.RootElement.TryGetProperty("chat", out var sent) ? sent.ValueKind : JsonValueKind.Null;
        Assert.Equal(args.Contains("--continue") ? JsonValueKind.Null : JsonValueKind.False, chat);
    }

    [Fact]
    public async Task A_single_task_refuses_a_workspace_it_would_not_use()
    {
        var (runner, server, stdout, stderr) = Setup(JobStatus.Completed);

        Assert.Equal(2, await runner.RunAsync(["run", "do it", "--worker", "codex", "--workspace", "w1"], CancellationToken.None));
        Assert.Contains("--workspace", stderr.ToString());
        Assert.DoesNotContain("workspace", stdout.ToString());
    }

    [Fact]
    public async Task Plan_only_planned_counts_as_success_and_is_sent_as_plan_only()
    {
        var (runner, server, _, _) = Setup(JobStatus.Planned, planOnly: true);

        var code = await runner.RunAsync(["run", "plan it", "--plan-only"], CancellationToken.None);

        Assert.Equal(0, code);
        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        Assert.True(body.RootElement.GetProperty("planOnly").GetBoolean());
    }

    [Fact]
    public async Task Request_carries_cli_values_over_repo_config()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, ".capataz.json"),
            """{ "testCommand": "repo test", "buildCommand": "repo build", "workers": ["codex"] }""");
        var (runner, server, _, _) = Setup(JobStatus.Completed);

        await runner.RunAsync(["run", "do it", "--test", "cli test", "--force-claude"], CancellationToken.None);

        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        var root = body.RootElement;
        Assert.Equal("cli test", root.GetProperty("testCommand").GetString());
        Assert.Equal("repo build", root.GetProperty("buildCommand").GetString());
        Assert.Equal("codex", root.GetProperty("allowedWorkers")[0].GetString());
        Assert.True(root.GetProperty("forceClaude").GetBoolean());
        Assert.Equal(Path.GetFullPath(_repo.Path), Path.GetFullPath(root.GetProperty("repoPath").GetString()!));
    }

    [Fact]
    public async Task Without_flags_the_mode_plan_model_and_effort_are_left_to_the_server()
    {
        var (runner, server, _, _) = Setup(JobStatus.Completed);

        await runner.RunAsync(["run", "do it"], CancellationToken.None);

        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        foreach (var name in new[] { "question", "skipPlan", "model", "effort" })
            Assert.False(body.RootElement.TryGetProperty(name, out _), name);
    }

    [Fact]
    public async Task Change_model_and_effort_are_sent()
    {
        var (runner, server, _, _) = Setup(JobStatus.Completed);

        await runner.RunAsync(["run", "do it", "--change", "--model", "opus", "--effort", "high"], CancellationToken.None);

        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        Assert.False(body.RootElement.GetProperty("question").GetBoolean());
        Assert.Equal("opus", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("high", body.RootElement.GetProperty("effort").GetString());
    }

    [Fact]
    public async Task A_job_without_changes_prints_the_decision_and_the_answer_and_exits_0()
    {
        var (runner, server, stdout, _) = Setup(JobStatus.Completed);
        server.Routes["GET jobs/job-1/events"] = _ => FakeCapatazHandler.Sse(
            ("1", "job.created", new { baseRef = "HEAD", decision = new { question = false, worker = "claude", model = "sonnet", effort = "low", plan = false, reason = "r", source = "haiku" } }),
            ("2", "job.completed", new { planOnly = false }));
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed) with
            {
                NoChanges = true, Answer = "nothing to change", IntegrationBranch = null, SuggestedMergeCommand = null,
            });

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("change · claude sonnet low · direct", stdout.ToString());
        Assert.Contains("nothing to change", stdout.ToString());
    }

    [Theory]
    [InlineData("run")]
    [InlineData("status")]
    public async Task Run_and_status_show_partial_cut_conversation_and_remote_behind(string command)
    {
        var (runner, server, stdout, stderr) = Setup(JobStatus.Completed);
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed) with
            {
                Partial = "items 2 and 3", ContextCut = true, Behind = new RemoteBehind("origin/main", "0123456789abcdef"),
            });

        var code = await runner.RunAsync(command == "run" ? ["run", "do it"] : ["status", "job-1"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Job job-1: completed (unverified, partial)", stdout.ToString());
        var text = command == "run" ? stderr.ToString() : stdout.ToString();
        Assert.Contains("delivered PARTIALLY, still to do: items 2 and 3", text);
        Assert.Contains(Reports.ContextCutMessage, text);
        Assert.Contains("behind origin/main (remote commit 0123456789)", text);
    }

    [Fact]
    public async Task Run_warns_about_a_remote_ahead_before_creating_the_job()
    {
        var (runner, server, _, stderr) = Setup(JobStatus.Completed);
        server.Routes["GET ui/remote"] = _ => FakeCapatazHandler.Json(
            new { behind = new RemoteBehind("origin/main", "0123456789abcdef") });

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("behind origin/main", stderr.ToString());
        var paths = server.Requests.Select(r => $"{r.Method.Method} {r.Path}").ToList();
        Assert.InRange(paths.IndexOf("GET ui/remote"), 0, paths.IndexOf("POST jobs") - 1);
    }

    [Fact]
    public async Task A_failing_remote_check_is_silent()
    {
        var (runner, server, _, stderr) = Setup(JobStatus.Completed);
        server.Routes["GET ui/remote"] = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.DoesNotContain("behind", stderr.ToString());
        Assert.Contains(server.Requests, r => r.Path == "ui/remote");
    }

    [Fact]
    public async Task Status_shows_the_decision_line()
    {
        var (runner, server, stdout, _) = Setup(JobStatus.Completed);
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed) with
            {
                Decision = new RouteDecision(true, "dsh", null, null, false, "r", "rules"),
            });

        Assert.Equal(0, await runner.RunAsync(["status", "job-1"], CancellationToken.None));
        Assert.Contains("read · dsh · direct · rules", stdout.ToString());
    }

    [Fact]
    public async Task Uncommitted_changes_only_warn_without_the_flag()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "wip.txt"), "wip");
        var (runner, server, _, stderr) = Setup(JobStatus.Completed);

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("uncommitted", stderr.ToString());
        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        Assert.False(body.RootElement.TryGetProperty("baseRef", out _));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Include_uncommitted_sends_the_snapshot_commit_as_base_ref()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "wip.txt"), "wip");
        var (runner, server, _, _) = Setup(JobStatus.Completed);

        var code = await runner.RunAsync(["run", "do it", "--include-uncommitted"], CancellationToken.None);

        Assert.Equal(0, code);
        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        var baseRef = body.RootElement.GetProperty("baseRef").GetString()!;
        var files = await _repo.Git.RunCheckedAsync(_repo.Path, ["ls-tree", "-r", "--name-only", baseRef]);
        Assert.Contains("wip.txt", files);
    }

    [Fact]
    public async Task Run_after_sends_the_wait_and_does_not_follow_the_job()
    {
        var (runner, server, stdout, _) = Setup(JobStatus.Completed);

        Assert.Equal(0, await runner.RunAsync(["run", "x", "--after", "a1,b2", "--until", "merged"], CancellationToken.None));

        using var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
        Assert.Equal(["a1", "b2"], body.RootElement.GetProperty("waitFor").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal("merged", body.RootElement.GetProperty("waitUntil").GetString());
        Assert.Contains("capataz release job-1", stdout.ToString());
        Assert.DoesNotContain(server.Requests, r => r.Path.EndsWith("/events", StringComparison.Ordinal));
    }

    public static TheoryData<string[]> UsageErrors => new()
    {
        new[] { "run", "x", "--until", "merged" },
        new[] { "run", "x", "--after", "a1", "--until", "someday" },
        new[] { "run", "x", "--after", "a1", "--worker", "dsh", "--test", "t" },
        new[] { "run" },
        new[] { "run", "x", "--worker", "dsh" }, // single worker needs a test command
        new[] { "run", "x", "--worker", "dsh", "--test", "t", "--plan-only" },
        new[] { "run", "x", "--include-uncommitted", "--base", "main" },
        new[] { "diff" },
        new[] { "stats", "--from", "not-a-date" },
        new[] { "frobnicate" },
        Array.Empty<string>(),
    };

    [Theory]
    [MemberData(nameof(UsageErrors))]
    public async Task Usage_errors_exit_2(string[] args)
    {
        var (runner, server, _, stderr) = Setup(JobStatus.Completed);

        var code = await runner.RunAsync(args, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.NotEmpty(stderr.ToString());
        Assert.DoesNotContain(server.Requests, r => r.Path == "jobs" && r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Invalid_repo_config_exits_2()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, ".capataz.json"), "{ not json");
        var (runner, _, _, stderr) = Setup(JobStatus.Completed);

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains(".capataz.json", stderr.ToString());
    }

    [Fact]
    public async Task Rejected_job_request_exits_2()
    {
        var (runner, server, _, stderr) = Setup(JobStatus.Completed);
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            new { title = "One or more validation errors occurred.", errors = new Dictionary<string, string[]> { ["testCommand"] = ["is required"] } },
            HttpStatusCode.BadRequest);

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("testCommand: is required", stderr.ToString());
    }

    [Fact]
    public async Task Missing_server_is_started_and_awaited()
    {
        var started = 0;
        var (runner, server, _, stderr) = Setup(JobStatus.Completed, launcher: _ =>
        {
            started++;
            return Task.FromResult(true);
        });
        var healthCalls = 0;
        server.Routes["GET health"] = _ => ++healthCalls < 3
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal(1, started);
        Assert.Contains("starting it in the background", stderr.ToString());
    }

    [Fact]
    public async Task Server_that_cannot_start_exits_2()
    {
        var (runner, server, _, _) = Setup(JobStatus.Completed, launcher: _ => Task.FromResult(false), healthy: false);

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(2, code);
        Assert.DoesNotContain(server.Requests, r => r.Path == "jobs" && r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Serve_asks_the_host_to_run_the_server()
    {
        var (runner, _, _, _) = Setup(JobStatus.Completed);
        Assert.Equal(CliRunner.RunServerExitCode, await runner.RunAsync(["serve"], CancellationToken.None));
    }

    [Theory]
    [InlineData("approved", 0)]
    [InlineData("rejected", 1)]
    [InlineData("failed", 1)]
    public async Task Single_worker_run_maps_task_status_to_exit_code(string status, int expected)
    {
        var (runner, server, _, _) = Setup(JobStatus.Completed);
        server.Routes["POST tasks"] = _ => FakeCapatazHandler.Json(new { id = "t-1", status = "queued" }, HttpStatusCode.Accepted);
        server.Routes["GET tasks/t-1/events"] = _ => FakeCapatazHandler.Sse(
            ("1", "task.created", new { }),
            ("2", status == "approved" ? "task.completed" : "task.failed", new { approved = status == "approved", reason = "x" }));
        server.Routes["GET tasks/t-1"] = _ => FakeCapatazHandler.Json(
            new { id = "t-1", status, summary = status, isTerminal = true, branch = "capataz/t-1" });

        var code = await runner.RunAsync(["run", "do it", "--worker", "dsh", "--test", "true"], CancellationToken.None);

        Assert.Equal(expected, code);
        using var body = JsonDocument.Parse(server.BodyOf("POST", "tasks")!);
        Assert.Equal("dsh", body.RootElement.GetProperty("worker").GetString());
        Assert.Equal("true", body.RootElement.GetProperty("testCommand").GetString());
    }

    [Fact]
    public async Task Stream_that_ends_early_reconnects_until_the_job_is_terminal()
    {
        var (runner, server, stdout, _) = Setup(JobStatus.Completed);
        var attempt = 0;
        var jobCalls = 0;
        server.Routes["GET jobs/job-1/events"] = _ => ++attempt == 1
            ? FakeCapatazHandler.Sse(("1", "job.created", new { baseRef = "HEAD" }))
            : FakeCapatazHandler.Sse(("2", "job.completed", new { planOnly = false }));
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", ++jobCalls <= 1 ? JobStatus.Running : JobStatus.Completed, terminal: jobCalls > 1));

        var code = await runner.RunAsync(["run", "do it"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal(2, attempt);
        Assert.Contains("job completed", stdout.ToString());
    }

    [Fact]
    public async Task Status_and_list_render_server_data()
    {
        var (runner, server, stdout, _) = Setup(JobStatus.Completed);
        server.Routes["GET jobs"] = _ => FakeCapatazHandler.Json(new[]
        {
            new { id = "job-1", status = "completed", repoPath = "r", prompt = "do it", estimatedCostUsd = 0.5m, durationMs = 1500, createdAt = DateTimeOffset.UtcNow, isTerminal = true },
        });

        Assert.Equal(0, await runner.RunAsync(["list"], CancellationToken.None));
        Assert.Equal(0, await runner.RunAsync(["status", "job-1"], CancellationToken.None));

        var text = stdout.ToString();
        Assert.Contains("job-1", text);
        Assert.Contains("$0.5000", text);
        Assert.Contains("git merge capataz/job-1", text);
    }

    [Fact]
    public async Task Unknown_job_exits_1()
    {
        var (runner, server, _, stderr) = Setup(JobStatus.Completed);
        server.Routes["GET jobs/nope"] = _ => FakeCapatazHandler.Json(new { title = "Job not found." }, HttpStatusCode.NotFound);

        Assert.Equal(1, await runner.RunAsync(["status", "nope"], CancellationToken.None));
        Assert.Contains("Job not found.", stderr.ToString());
    }

    [Fact]
    public async Task Stop_when_the_server_is_down_is_not_an_error()
    {
        var (runner, _, stdout, _) = Setup(JobStatus.Completed, healthy: false);

        Assert.Equal(0, await runner.RunAsync(["stop"], CancellationToken.None));
        Assert.Contains("not running", stdout.ToString());
    }
}
