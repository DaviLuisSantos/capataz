using System.Net;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The interactive CLI session, driven through a redirected stdin and an in-memory server.</summary>
public class InteractiveSessionTests : IAsyncLifetime
{
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _repo.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Every POST /jobs creates job-1, job-2, ... which all finish with <paramref name="finalStatus"/>.</summary>
    private (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Setup(
        string input, JobStatus finalStatus = JobStatus.Completed)
    {
        var server = new FakeCapatazHandler();
        var created = 0;
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job($"job-{++created}", JobStatus.Planning, terminal: false), HttpStatusCode.Accepted);
        foreach (var id in new[] { "job-1", "job-2", "job-3" })
        {
            var jobId = id;
            server.Routes[$"GET jobs/{jobId}"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job(jobId, finalStatus));
            server.Routes[$"GET jobs/{jobId}/events"] = _ => FakeCapatazHandler.Sse(
                ("1", "job.created", new { baseRef = "HEAD" }),
                ("2", "plan.requested", new { attempt = 1 }),
                ("3", finalStatus == JobStatus.Failed ? "job.failed" : "job.completed", new { planOnly = false, reason = "tests failed" }));
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, server)
        {
            WorkingDirectory = _repo.Path,
            Input = new StringReader(input),
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
            ServerStartTimeout = TimeSpan.FromSeconds(10),
        };
        return (runner, server, stdout, stderr);
    }

    private static List<JsonDocument> JobPosts(FakeCapatazHandler server) =>
        server.Requests.Where(r => r.Method == HttpMethod.Post && r.Path == "jobs")
            .Select(r => JsonDocument.Parse(r.Body)).ToList();

    [Theory]
    [InlineData("run|x", null, true)]
    [InlineData("run|x|--kind|motion", null, false)]
    [InlineData("run|x", "motion", false)]
    [InlineData("run|x|--kind|code", "motion", true)]
    [InlineData("chat", null, true)]
    [InlineData("chat", "motion", false)]
    [InlineData("chat", "general", false)]
    [InlineData("chat", "document", false)]
    public async Task Only_code_is_warned_about_a_missing_test_command(string args, string? folderKind, bool warned)
    {
        if (folderKind is not null)
            File.WriteAllText(Path.Combine(_repo.Path, ".capataz.json"), $$"""{"kind":"{{folderKind}}"}""");
        var (runner, _, _, stderr) = Setup("/sair\n");

        await runner.RunAsync(args.Split('|'), CancellationToken.None);

        // The warning of the start; the job of the fake server is of code and may say it again at the end.
        Assert.Equal(warned, stderr.ToString().Contains("Warning: no test command", StringComparison.Ordinal));
        // A folder that says no kind may still get other work: the session warns of code only.
        if (warned && args == "chat")
            Assert.Contains("changes to code finish without verification", stderr.ToString());
    }

    [Fact]
    public async Task A_request_creates_a_job_and_prints_the_outcome()
    {
        var (runner, server, stdout, _) = Setup("add a version flag\n/sair\n");

        var code = await runner.RunAsync(["chat", "--test", "run-tests"], CancellationToken.None);

        Assert.Equal(0, code);
        var posts = JobPosts(server);
        var body = Assert.Single(posts).RootElement;
        Assert.Equal("add a version flag", body.GetProperty("prompt").GetString());
        Assert.Equal("run-tests", body.GetProperty("testCommand").GetString());
        Assert.Equal(Path.GetFullPath(_repo.Path), Path.GetFullPath(body.GetProperty("repoPath").GetString()!));
        Assert.False(body.TryGetProperty("continuesFrom", out _));
        var text = stdout.ToString();
        Assert.Contains("Capataz - interactive session", text);
        Assert.Contains("Job job-1 created.", text);
        Assert.Contains("job completed", text);
        Assert.Contains("Job job-1: completed", text);
        Assert.Contains("git merge capataz/job-1", text);
    }

    [Fact]
    public async Task Chat_sends_origin_with_cli_channel()
    {
        var (runner, server, _, _) = Setup("add a version flag\n/sair\n");

        await runner.RunAsync(["chat", "--test", "run-tests"], CancellationToken.None);

        var posts = JobPosts(server);
        var body = Assert.Single(posts).RootElement;
        Assert.True(body.TryGetProperty("origin", out var origin), "origin property should be present");
        Assert.Equal("cli", origin.GetProperty("channel").GetString());
        Assert.Null(origin.GetProperty("client").GetString());
        Assert.Null(origin.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task The_second_request_continues_the_delivered_job()
    {
        var (runner, server, stdout, _) = Setup("first\nsecond\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        var second = posts[1].RootElement;
        Assert.Equal("job-1", second.GetProperty("continuesFrom").GetString());
        Assert.Equal("second", second.GetProperty("prompt").GetString());
        Assert.False(second.TryGetProperty("repoPath", out _));
        Assert.Contains("Job job-2 created (continues job-1).", stdout.ToString());
    }

    [Fact]
    public async Task Novo_starts_a_fresh_conversation()
    {
        var (runner, server, _, _) = Setup("first\n/novo\nsecond\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        Assert.False(posts[1].RootElement.TryGetProperty("continuesFrom", out _));
        Assert.True(posts[1].RootElement.TryGetProperty("repoPath", out _));
    }

    [Fact]
    public async Task A_job_that_did_not_deliver_is_not_continued()
    {
        var (runner, server, stdout, _) = Setup("first\nsecond\n/sair\n", JobStatus.Failed);

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        Assert.False(posts[1].RootElement.TryGetProperty("continuesFrom", out _));
        Assert.Contains("Job job-1: failed", stdout.ToString());
    }

    [Fact]
    public async Task Planejar_forces_a_plan_for_the_next_request_only()
    {
        var (runner, server, _, _) = Setup("/planejar\nfirst\nsecond\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.False(posts[0].RootElement.GetProperty("skipPlan").GetBoolean());
        Assert.False(posts[1].RootElement.TryGetProperty("skipPlan", out _));
    }

    [Fact]
    public async Task Pergunta_with_text_asks_a_question_and_prints_the_answer()
    {
        var (runner, server, stdout, _) = Setup("/pergunta what is pending?\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(AnsweredQuestion("job-1", "nothing is pending"));

        await runner.RunAsync(["chat"], CancellationToken.None);

        var body = Assert.Single(JobPosts(server)).RootElement;
        Assert.Equal("what is pending?", body.GetProperty("prompt").GetString());
        Assert.True(body.GetProperty("question").GetBoolean());
        Assert.Contains("nothing is pending", stdout.ToString());
        Assert.DoesNotContain("/merge to bring", stdout.ToString());
    }

    [Fact]
    public async Task Pergunta_without_text_applies_to_the_next_request_only_and_the_session_continues_from_it()
    {
        var (runner, server, _, _) = Setup("/pergunta\nfirst\nsecond\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(AnsweredQuestion("job-1", "answer"));

        await runner.RunAsync(["chat"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.Equal(2, posts.Count);
        Assert.True(posts[0].RootElement.GetProperty("question").GetBoolean());
        Assert.False(posts[1].RootElement.TryGetProperty("question", out _));
        Assert.Equal("job-1", posts[1].RootElement.GetProperty("continuesFrom").GetString());
    }

    [Fact]
    public async Task Pergunta_after_a_delivered_job_continues_from_it()
    {
        var (runner, server, _, _) = Setup("first\n/pergunta why?\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var second = JobPosts(server)[1].RootElement;
        Assert.True(second.GetProperty("question").GetBoolean());
        Assert.Equal("job-1", second.GetProperty("continuesFrom").GetString());
    }

    [Fact]
    public async Task A_question_does_not_send_the_configured_workers()
    {
        var (runner, server, _, _) = Setup("/pergunta why?\n/sair\n");

        await runner.RunAsync(["chat", "--workers", "codex"], CancellationToken.None);

        var body = Assert.Single(JobPosts(server)).RootElement;
        Assert.False(body.TryGetProperty("allowedWorkers", out _));
    }

    [Fact]
    public async Task Alterar_marks_only_the_next_request_as_a_change()
    {
        var (runner, server, _, _) = Setup("/alterar first\nsecond\n/sair\n");

        await runner.RunAsync(["chat", "--workers", "codex"], CancellationToken.None);

        var posts = JobPosts(server);
        Assert.False(posts[0].RootElement.GetProperty("question").GetBoolean());
        Assert.Equal("codex", posts[0].RootElement.GetProperty("allowedWorkers")[0].GetString());
        Assert.False(posts[1].RootElement.TryGetProperty("question", out _));
    }

    [Fact]
    public async Task A_job_without_changes_prints_the_answer_and_is_continued()
    {
        var (runner, server, stdout, _) = Setup("first\nsecond\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed) with
            {
                NoChanges = true, Answer = "nothing to change", IntegrationBranch = null, SuggestedMergeCommand = null,
            });

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Contains("nothing to change", stdout.ToString());
        Assert.Equal("job-1", JobPosts(server)[1].RootElement.GetProperty("continuesFrom").GetString());
    }

    [Fact]
    public async Task A_step_limit_warning_is_reported_in_the_outcome()
    {
        var (runner, server, _, stderr) = Setup("first\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed) with
            {
                Subtasks =
                [
                    new SubtaskState
                    {
                        Id = "s1", Title = "t", Worker = "dsh", DependsOn = [],
                        Status = SubtaskStatus.Succeeded, Warning = "step limit reached: partial work delivered",
                    },
                ],
            });

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Contains("Warning: step limit reached: partial work delivered", stderr.ToString());
    }

    [Fact]
    public async Task Partial_cut_conversation_and_remote_behind_are_reported_in_the_outcome()
    {
        var (runner, server, stdout, stderr) = Setup("first\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Completed) with
            {
                Partial = "items 2 and 3", ContextCut = true, Behind = new RemoteBehind("origin/main", "0123456789abcdef"),
            });

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Contains("Job job-1: completed (unverified, partial)", stdout.ToString());
        var text = stderr.ToString();
        Assert.Contains("delivered PARTIALLY, missing: items 2 and 3", text);
        Assert.Contains("was cut", text);
        Assert.Contains("behind origin/main (remote commit 0123456789)", text);
    }

    [Fact]
    public async Task Every_request_checks_the_remote_before_creating_the_job()
    {
        var (runner, server, _, stderr) = Setup("first\nsecond\n/sair\n");
        server.Routes["GET ui/remote"] = _ => FakeCapatazHandler.Json(
            new { behind = new RemoteBehind("origin/main", "0123456789abcdef") });

        await runner.RunAsync(["chat"], CancellationToken.None);

        var calls = server.Requests.Select(r => $"{r.Method.Method} {r.Path}")
            .Where(c => c is "GET ui/remote" or "POST jobs").ToArray();
        Assert.Equal(new[] { "GET ui/remote", "POST jobs", "GET ui/remote", "POST jobs" }, calls);
        Assert.Contains("behind origin/main", stderr.ToString());
    }

    private static JobState AnsweredQuestion(string id, string answer) =>
        FakeCapatazHandler.Job(id, JobStatus.Completed) with
        {
            Question = true, Answer = answer, IntegrationBranch = null, SuggestedMergeCommand = null,
        };

    [Fact]
    public async Task Executar_runs_the_plan_of_the_last_planned_job_with_worker_swaps()
    {
        var (runner, server, stdout, _) = Setup("plan it\n/executar s1=codex\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Planned, planOnly: true));
        server.Routes["POST jobs/job-1/execute"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false), HttpStatusCode.Accepted);

        await runner.RunAsync(["chat"], CancellationToken.None);

        var execute = Assert.Single(server.Requests, r => r.Method == HttpMethod.Post && r.Path == "jobs/job-1/execute");
        Assert.Equal("codex", JsonDocument.Parse(execute.Body).RootElement.GetProperty("workers").GetProperty("s1").GetString());
        Assert.Contains("running the plan", stdout.ToString());
    }

    [Fact]
    public async Task A_planned_job_is_continued_by_the_next_request()
    {
        var (runner, server, stdout, _) = Setup("first\nsecond\n/sair\n");
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Planned, planOnly: true));

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal("job-1", JobPosts(server)[1].RootElement.GetProperty("continuesFrom").GetString());
        Assert.Contains("/executar", stdout.ToString());
    }

    [Fact]
    public async Task Retomar_resumes_the_job_and_follows_it()
    {
        var (runner, server, stdout, _) = Setup("first\n/retomar\n/sair\n");
        server.Routes["POST jobs/job-1/resume"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", JobStatus.Running, terminal: false), HttpStatusCode.Accepted);

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Contains(server.Requests, r => r.Method == HttpMethod.Post && r.Path == "jobs/job-1/resume");
        Assert.Contains("resumed", stdout.ToString());
    }

    [Fact]
    public async Task Model_effort_and_review_options_are_sent_with_the_requests()
    {
        var (runner, server, _, _) = Setup("/modelo opus\n/esforco high\n/revisar on\nfirst\n/sair\n");

        await runner.RunAsync(["chat"], CancellationToken.None);

        var body = Assert.Single(JobPosts(server)).RootElement;
        Assert.Equal("opus", body.GetProperty("model").GetString());
        Assert.Equal("high", body.GetProperty("effort").GetString());
        Assert.True(body.GetProperty("review").GetBoolean());
    }

    [Fact]
    public void Run_accepts_continue_and_chat_does_not()
    {
        Assert.Null(CliArgs.Parse(["run", "--continue", "job-1", "x"]).Error);
        Assert.NotNull(CliArgs.Parse(["chat", "--continue", "job-1"]).Error);
        Assert.Contains("--continue", CliArgs.Usage);
    }

    [Fact]
    public async Task Merge_calls_the_route_of_the_last_job_and_reports_it()
    {
        var (runner, server, stdout, _) = Setup("first\n/merge\n/sair\n");
        server.Routes["POST jobs/job-1/merge"] = _ => FakeCapatazHandler.Json(
            new MergeResponse(MergeStatuses.Merged, "capataz/job-1", "0123456789abcdef", null));

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(server.Requests, r => r.Method == HttpMethod.Post && r.Path == "jobs/job-1/merge");
        Assert.Contains("Merged: capataz/job-1", stdout.ToString());
    }

    [Fact]
    public async Task Merge_says_what_was_renamed()
    {
        var (runner, server, stdout, _) = Setup("first\n/merge\n/sair\n");
        server.Routes["POST jobs/job-1/merge"] = _ => FakeCapatazHandler.Json(
            new MergeResponse(MergeStatuses.Merged, "capataz/job-1", "0123456789abcdef",
                "Merged capataz/job-1 into main. What was there was kept as out/a.anterior.md. These could not get their name back: b.anterior.md (in use)."));

        await runner.RunAsync(["chat"], CancellationToken.None);

        // Only the interface's own text; the other languages are in TextsTests.
        Assert.Contains("What was already in the folder was kept as out/a.anterior.md.", stdout.ToString());
    }

    [Fact]
    public async Task Merge_refused_with_409_shows_the_reason_and_keeps_the_session()
    {
        var (runner, server, _, stderr) = Setup("/merge job-9\n/sair\n");
        server.Routes["POST jobs/job-9/merge"] = _ => FakeCapatazHandler.Json(
            new MergeResponse(MergeStatuses.Dirty, null, null, "uncommitted changes"), HttpStatusCode.Conflict);

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Not merged (dirty)", stderr.ToString());
        Assert.Contains("uncommitted changes", stderr.ToString());
    }

    [Fact]
    public async Task Descartar_calls_discard_and_stops_continuing_that_job()
    {
        var (runner, server, stdout, _) = Setup("first\n/descartar\nsecond\n/sair\n");
        server.Routes["POST jobs/job-1/discard"] = _ => FakeCapatazHandler.Json(new { deleted = new[] { "capataz/job-1" } });

        await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Contains(server.Requests, r => r.Method == HttpMethod.Post && r.Path == "jobs/job-1/discard");
        Assert.Contains("branches deleted: capataz/job-1", stdout.ToString());
        var posts = JobPosts(server);
        Assert.False(posts[1].RootElement.TryGetProperty("continuesFrom", out _));
    }

    [Fact]
    public async Task Unknown_command_shows_the_help_and_creates_no_job()
    {
        var (runner, server, stdout, _) = Setup("/frobnicar\n/sair\n");

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        var text = stdout.ToString();
        Assert.Contains("Unknown command: /frobnicar", text);
        Assert.Contains("/merge", text);
        Assert.Empty(JobPosts(server));
    }

    [Fact]
    public async Task Server_errors_do_not_end_the_session()
    {
        var (runner, server, stdout, stderr) = Setup("first\nsecond\n/sair\n");
        var calls = 0;
        server.Routes["POST jobs"] = _ => ++calls == 1
            ? FakeCapatazHandler.Json(new { title = "One or more validation errors occurred.", errors = new Dictionary<string, string[]> { ["prompt"] = ["is required"] } }, HttpStatusCode.BadRequest)
            : FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-1", JobStatus.Planning, terminal: false), HttpStatusCode.Accepted);

        var code = await runner.RunAsync(["chat"], CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("prompt: is required", stderr.ToString());
        Assert.Contains("Job job-1: completed", stdout.ToString());
    }

    [Fact]
    public async Task End_of_input_leaves_the_session()
    {
        var (runner, server, _, _) = Setup("");

        Assert.Equal(0, await runner.RunAsync(["chat"], CancellationToken.None));
        Assert.Empty(JobPosts(server));
    }

    [Fact]
    public async Task No_arguments_with_an_input_opens_the_session()
    {
        var (runner, _, stdout, _) = Setup("/sair\n");

        Assert.Equal(0, await runner.RunAsync([], CancellationToken.None));
        Assert.Contains("Capataz - interactive session", stdout.ToString());
    }

    [Fact]
    public async Task Help_lists_the_interactive_mode()
    {
        var (runner, _, stdout, _) = Setup("");

        Assert.Equal(0, await runner.RunAsync(["help"], CancellationToken.None));
        Assert.Contains("chat", stdout.ToString());
        Assert.Contains("Interactive session", stdout.ToString());
    }

    [Fact]
    public void Chat_accepts_run_settings_but_not_plan_only()
    {
        Assert.Null(CliArgs.Parse(["chat", "--test", "t", "--build", "b", "--workers", "codex", "--force-claude"]).Error);
        Assert.NotNull(CliArgs.Parse(["chat", "--plan-only"]).Error);
    }
}
