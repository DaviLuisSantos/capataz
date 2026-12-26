using Capataz.Cli;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CliArgsTests
{
    [Fact]
    public void Team_profile_parses_for_run_and_chat_and_forces_planning()
    {
        var run = CliArgs.Parse(["run", "Implement the feature", "--profile", "reviewed"]);
        Assert.Null(run.Error);
        Assert.Equal("reviewed", run.Get("profile"));
        var settings = RunSettings.Resolve(run, null);
        Assert.Equal("reviewed", settings.Profile);
        Assert.True(settings.ForcePlan);
        Assert.False(settings.SkipPlan);
        var chat = CliArgs.Parse(["chat", "--profile=reviewed"]);
        Assert.Null(chat.Error);
        Assert.Equal("reviewed", RunSettings.Resolve(chat, null).Profile);
    }

    [Fact]
    public void Run_parses_prompt_values_and_flags()
    {
        var a = CliArgs.Parse(["run", "fix the bug", "--test", "dotnet test", "--build=dotnet build",
            "--workers", "codex, dsh", "--plan-only", "--base", "main", "--include-uncommitted", "--force-claude"]);

        Assert.Null(a.Error);
        Assert.Equal("run", a.Command);
        Assert.Equal("fix the bug", a.PositionalText);
        Assert.Equal("dotnet test", a.Get("test"));
        Assert.Equal("dotnet build", a.Get("build"));
        Assert.Equal(["codex", "dsh"], CliArgs.SplitList(a.Get("workers")));
        Assert.Equal("main", a.Get("base"));
        Assert.True(a.Has("plan-only"));
        Assert.True(a.Has("include-uncommitted"));
        Assert.True(a.Has("force-claude"));
        Assert.False(a.Has("help"));
    }

    [Fact]
    public void Unquoted_words_are_joined_into_the_prompt()
    {
        var a = CliArgs.Parse(["run", "fix", "the", "bug"]);
        Assert.Null(a.Error);
        Assert.Equal("fix the bug", a.PositionalText);
    }

    [Fact]
    public void Option_value_may_start_with_a_dash()
    {
        var a = CliArgs.Parse(["run", "x", "--test", "--weird"]);
        Assert.Null(a.Error);
        Assert.Equal("--weird", a.Get("test"));
    }

    [Fact]
    public void Double_dash_makes_the_rest_positional()
    {
        var a = CliArgs.Parse(["run", "--", "--not-an-option"]);
        Assert.Null(a.Error);
        Assert.Equal("--not-an-option", a.PositionalText);
    }

    [Fact]
    public void Stats_accepts_from_and_to()
    {
        var a = CliArgs.Parse(["stats", "--from", "2026-11-01", "--to=2026-11-30"]);
        Assert.Null(a.Error);
        Assert.Equal("2026-11-01", a.Get("from"));
        Assert.Equal("2026-11-30", a.Get("to"));
    }

    public static TheoryData<string> BadCommandLines => new()
    {
        "run x --bogus",
        "run x --test",
        "run x --plan-only=yes",
        "list --plan-only",
        "stats --test x",
        "nope",
    };

    [Theory]
    [MemberData(nameof(BadCommandLines))]
    public void Bad_input_is_a_usage_error(string commandLine) =>
        Assert.NotNull(CliArgs.Parse(commandLine.Split(' ')).Error);

    [Fact]
    public void No_arguments_is_a_usage_error() =>
        Assert.NotNull(CliArgs.Parse([]).Error);

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public void Help_is_recognised(string arg)
    {
        var a = CliArgs.Parse([arg]);
        Assert.Null(a.Error);
        Assert.Equal("help", a.Command);
    }

    [Theory]
    [InlineData("--help", true)]
    [InlineData("-h", true)]
    [InlineData("-?", true)]
    [InlineData("help", true)]
    [InlineData("--version", true)]
    [InlineData("-v", true)]
    [InlineData("version", true)]
    [InlineData("status", true)]
    [InlineData("serve", false)]
    [InlineData("--urls=http://127.0.0.1:1", false)]
    [InlineData("--Capataz:Port=5318", false)]
    public void The_executable_tells_client_commands_from_server_arguments(string arg, bool client) =>
        Assert.Equal(client, CliArgs.IsClientCommand([arg]));

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    [InlineData("version")]
    public async Task Version_is_printed_without_a_server(string arg)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var launched = false;
        var cli = new CliRunner(output, error, serverLauncher: _ => Task.FromResult(launched = true));

        Assert.Equal(0, await cli.RunAsync([arg], CancellationToken.None));

        Assert.StartsWith("capataz ", output.ToString());
        Assert.Equal("", error.ToString());
        Assert.False(launched);
    }

    [Fact]
    public void Help_flag_after_a_command_is_kept()
    {
        var a = CliArgs.Parse(["run", "--help"]);
        Assert.Null(a.Error);
        Assert.True(a.Has("help"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ")]
    public void Empty_lists_are_null(string? raw) =>
        Assert.Null(CliArgs.SplitList(raw));

    [Fact]
    public void Plan_flag_is_accepted_for_run_and_off_by_default()
    {
        var a = CliArgs.Parse(["run", "x", "--plan"]);
        Assert.Null(a.Error);
        Assert.True(a.Has("plan"));
        Assert.False(CliArgs.Parse(["run", "x"]).Has("plan"));
        Assert.NotNull(CliArgs.Parse(["list", "--plan"]).Error);
    }

    [Fact]
    public void Adopt_folder_flag_is_accepted_for_run_only_and_reaches_the_settings()
    {
        var a = CliArgs.Parse(["run", "x", "--adopt-folder"]);
        Assert.Null(a.Error);
        Assert.True(RunSettings.Resolve(a, null).AdoptFolder);
        Assert.False(RunSettings.Resolve(CliArgs.Parse(["run", "x"]), null).AdoptFolder);
        Assert.NotNull(CliArgs.Parse(["chat", "--adopt-folder"]).Error);
    }

    [Fact]
    public void Question_flag_is_accepted_for_run_only()
    {
        var a = CliArgs.Parse(["run", "x", "--question"]);
        Assert.Null(a.Error);
        Assert.True(a.Has("question"));
        Assert.NotNull(CliArgs.Parse(["chat", "--question"]).Error);
    }

    [Theory]
    [InlineData("--plan-only")]
    [InlineData("--worker=dsh")]
    public async Task Question_cannot_be_combined_with(string option)
    {
        var stderr = new StringWriter();
        var runner = new CliRunner(new StringWriter(), stderr);

        Assert.Equal(2, await runner.RunAsync(["run", "x", "--question", option], CancellationToken.None));
        Assert.Contains("--question", stderr.ToString());
    }

    [Fact]
    public void Change_model_and_effort_are_accepted_for_run_only()
    {
        var a = CliArgs.Parse(["run", "x", "--change", "--model", "opus", "--effort=high"]);
        Assert.Null(a.Error);
        Assert.True(a.Has("change"));
        var s = RunSettings.Resolve(a, null);
        Assert.Equal("opus", s.Model);
        Assert.Equal("high", s.Effort);
        Assert.NotNull(CliArgs.Parse(["chat", "--change"]).Error);
        Assert.NotNull(CliArgs.Parse(["list", "--model", "opus"]).Error);
    }

    [Fact]
    public async Task Question_and_change_are_exclusive()
    {
        var stderr = new StringWriter();
        var runner = new CliRunner(new StringWriter(), stderr);

        Assert.Equal(2, await runner.RunAsync(["run", "x", "--question", "--change"], CancellationToken.None));
        Assert.Contains("--change", stderr.ToString());
    }

    [Fact]
    public void Run_settings_default_to_automatic_plan_and_separate_plan_from_skip_plan()
    {
        var none = RunSettings.Resolve(CliArgs.Parse(["run", "x"]), null);
        Assert.False(none.SkipPlan);
        Assert.False(none.ForcePlan);
        var plan = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--plan"]), null);
        Assert.True(plan.ForcePlan);
        Assert.False(plan.SkipPlan);
        var both = RunSettings.Resolve(CliArgs.Parse(["run", "x", "--plan", "--skip-plan"]), null);
        Assert.True(both.ForcePlan && both.SkipPlan);
    }

    [Fact]
    public async Task Run_continue_builds_on_the_given_job_and_inherits_the_rest()
    {
        var dir = Directory.CreateTempSubdirectory("capataz-continue-");
        try
        {
            var server = new FakeCapatazHandler();
            server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
            server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
                FakeCapatazHandler.Job("job-2", Capataz.Core.Jobs.JobStatus.Planning, terminal: false), System.Net.HttpStatusCode.Accepted);
            server.Routes["GET jobs/job-2"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-2", Capataz.Core.Jobs.JobStatus.Completed));
            server.Routes["GET jobs/job-2/events"] = _ => FakeCapatazHandler.Sse(("1", "job.completed", new { planOnly = false }));
            var stdout = new StringWriter();
            var runner = new CliRunner(stdout, new StringWriter(), server)
            {
                WorkingDirectory = dir.FullName,
                ReconnectDelay = TimeSpan.FromMilliseconds(10),
            };

            var code = await runner.RunAsync(["run", "now", "also", "--continue", "job-1", "--model=opus"], CancellationToken.None);

            Assert.Equal(0, code);
            Assert.Contains("continues job-1", stdout.ToString());
            using var body = System.Text.Json.JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
            Assert.Equal("job-1", body.RootElement.GetProperty("continuesFrom").GetString());
            Assert.Equal("now also", body.RootElement.GetProperty("prompt").GetString());
            Assert.Equal("opus", body.RootElement.GetProperty("model").GetString());
            // Null fields are not written, so the repository is simply not in the body: the server takes it from the job.
            Assert.False(body.RootElement.TryGetProperty("repoPath", out var repoPath) && repoPath.ValueKind != System.Text.Json.JsonValueKind.Null);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("run x --continue")]
    [InlineData("run x --continue=")]
    [InlineData("run x --continue job-1 --worker dsh")]
    [InlineData("run x --continue job-1 --base main")]
    [InlineData("run x --continue job-1 --include-uncommitted")]
    public async Task Run_continue_usage_errors_exit_with_2(string commandLine)
    {
        var stderr = new StringWriter();
        var runner = new CliRunner(new StringWriter(), stderr);

        Assert.Equal(2, await runner.RunAsync(commandLine.Split(' '), CancellationToken.None));
        Assert.Contains("--", stderr.ToString());
    }

    [Fact]
    public void Continue_is_not_an_option_of_other_commands() =>
        Assert.NotNull(CliArgs.Parse(["list", "--continue", "job-1"]).Error);

    [Fact]
    public async Task Run_sends_origin_with_cli_channel()
    {
        var repo = await TempGitRepo.CreateAsync();
        try
        {
            var server = new FakeCapatazHandler();
            server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
            server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
                FakeCapatazHandler.Job("job-1", Capataz.Core.Jobs.JobStatus.Planning, terminal: false), System.Net.HttpStatusCode.Accepted);
            server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(FakeCapatazHandler.Job("job-1", Capataz.Core.Jobs.JobStatus.Completed));
            server.Routes["GET jobs/job-1/events"] = _ => FakeCapatazHandler.Sse(("1", "job.completed", new { planOnly = false }));
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var runner = new CliRunner(stdout, stderr, server)
            {
                WorkingDirectory = repo.Path,
                ReconnectDelay = TimeSpan.FromMilliseconds(10),
            };

            var code = await runner.RunAsync(["run", "fix the bug", "--test", "exit 0"], CancellationToken.None);

            var stderrText = stderr.ToString();
            var stdoutText = stdout.ToString();
            Assert.True(code == 0, $"Exit code was {code}. STDOUT: {stdoutText} STDERR: {stderrText}");
            using var body = System.Text.Json.JsonDocument.Parse(server.BodyOf("POST", "jobs")!);
            var root = body.RootElement;
            Assert.True(root.TryGetProperty("origin", out var origin), "origin property should be present");
            Assert.Equal("cli", origin.GetProperty("channel").GetString());
            Assert.Null(origin.GetProperty("client").GetString());
            Assert.Null(origin.GetProperty("sessionId").GetString());
        }
        finally
        {
            repo.Dispose();
        }
    }

    [Fact]
    public void Update_accepts_channel_version_rollback_check_and_force()
    {
        var a = CliArgs.Parse(["update", "--channel", "stable", "--version=0.2.0", "--rollback", "--check", "--force"]);
        Assert.Null(a.Error);
        Assert.Equal("stable", a.Get("channel"));
        Assert.Equal("0.2.0", a.Get("version"));
        Assert.True(a.Has("rollback") && a.Has("check") && a.Has("force"));
    }

    [Fact]
    public void Status_takes_a_value_for_memory_and_is_a_flag_of_update()
    {
        Assert.Equal("active", CliArgs.Parse(["memory", "list", "--status", "active"]).Get("status"));
        Assert.True(CliArgs.Parse(["update", "--status"]).Has("status"));
    }

    [Fact]
    public async Task Reply_answers_the_only_pending_question()
    {
        var parsed = CliArgs.Parse(["reply", "job-1", "use B", "--question", "q9"]);
        Assert.Null(parsed.Error);
        Assert.Equal("q9", parsed.Get("question"));

        var server = new FakeCapatazHandler();
        server.Routes["GET jobs/job-1"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job("job-1", Capataz.Core.Jobs.JobStatus.Running, terminal: false) with
            {
                PendingQuestions = [new Capataz.Core.Events.WorkerQuestionAsked("q1", "s1", "A or B?")],
            });
        server.Routes["POST jobs/job-1/questions/q1/reply"] = _ => FakeCapatazHandler.Json(new { ok = true });
        var runner = new CliRunner(new StringWriter(), new StringWriter(), server);

        Assert.Equal(0, await runner.RunAsync(["reply", "job-1", "use", "B"], CancellationToken.None));

        using var body = System.Text.Json.JsonDocument.Parse(server.BodyOf("POST", "jobs/job-1/questions/q1/reply")!);
        Assert.Equal("use B", body.RootElement.GetProperty("answer").GetString());
    }

    [Fact]
    public async Task Retry_sends_the_other_worker_and_from_scratch()
    {
        string[] args = ["retry", "job-1", "s1", "--worker", "codex", "--from-scratch"];
        var parsed = CliArgs.Parse(args);
        Assert.Null(parsed.Error);
        Assert.Equal("codex", parsed.Get("worker"));
        Assert.True(parsed.Has("from-scratch"));

        var server = new FakeCapatazHandler();
        server.Routes["POST jobs/job-1/subtasks/s1/retry"] = _ => FakeCapatazHandler.Json(new { ok = true });
        var runner = new CliRunner(new StringWriter(), new StringWriter(), server);

        Assert.Equal(0, await runner.RunAsync(args, CancellationToken.None));

        using var body = System.Text.Json.JsonDocument.Parse(server.BodyOf("POST", "jobs/job-1/subtasks/s1/retry")!);
        Assert.Equal("codex", body.RootElement.GetProperty("worker").GetString());
        Assert.True(body.RootElement.GetProperty("fromScratch").GetBoolean());
    }

    [Fact]
    public async Task Pr_sends_its_options_and_a_pause_of_a_finished_job_fails()
    {
        var server = new FakeCapatazHandler();
        server.Routes["POST jobs/job-1/pr"] = _ => FakeCapatazHandler.Json(
            new Capataz.Core.Contracts.PullRequestResponse("opened", 7, "https://github.com/o/r/pull/7", "capataz/job-1", null));
        server.Routes["POST jobs/job-1/pause"] = _ => FakeCapatazHandler.Json(
            new Capataz.Core.Contracts.PauseResponse("notRunning"), System.Net.HttpStatusCode.Conflict);
        var stdout = new StringWriter();
        var runner = new CliRunner(stdout, new StringWriter(), server);

        Assert.Equal(0, await runner.RunAsync(["pr", "job-1", "--title", "Fix", "--base", "main", "--draft"], CancellationToken.None));
        Assert.Equal(1, await runner.RunAsync(["pause", "job-1"], CancellationToken.None));

        Assert.Contains("https://github.com/o/r/pull/7", stdout.ToString());
        using var body = System.Text.Json.JsonDocument.Parse(server.BodyOf("POST", "jobs/job-1/pr")!);
        Assert.Equal("Fix", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("main", body.RootElement.GetProperty("base").GetString());
        Assert.True(body.RootElement.GetProperty("draft").GetBoolean());
    }

    [Fact]
    public async Task Golden_eval_exits_with_1_when_the_run_regressed()
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        server.Routes["GET golden/eval?run=golden-2"] = _ => FakeCapatazHandler.Json(new Capataz.Core.Stats.GoldenEvalReport(
            "golden-2", "golden-1", 40, 90, 50, true,
            [new Capataz.Core.Stats.GoldenTrajectory("t1", "job-1", false, 3, 0, 0, null, 40)]));
        var stdout = new StringWriter();
        var runner = new CliRunner(stdout, new StringWriter(), server);

        Assert.Equal(1, await runner.RunAsync(["golden", "eval", "--run", "golden-2"], CancellationToken.None));

        Assert.Contains("t1", stdout.ToString());
        Assert.Equal(2, await runner.RunAsync(["golden", "report", "--run", "golden-2"], CancellationToken.None));
    }

    [Fact]
    public void Uninstall_accepts_keep_data_and_yes_and_rejects_update_options()
    {
        var a = CliArgs.Parse(["uninstall", "--keep-data", "--yes"]);
        Assert.Null(a.Error);
        Assert.True(a.Has("keep-data") && a.Has("yes"));
        Assert.NotNull(CliArgs.Parse(["uninstall", "--channel", "beta"]).Error);
    }
}
