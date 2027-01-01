using Capataz.Core.Approvals;
using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Workers;

namespace Capataz.Tests;

public class ClaudeWorkerTests
{
    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-worker-result.json");

    [Fact]
    public void Parses_tokens_cost_and_message_from_fixture()
    {
        var parsed = ClaudeWorker.Parse(File.ReadAllText(FixturePath));

        Assert.False(parsed.IsError);
        Assert.Equal("Fixed the broken file and removed the stray marker.", parsed.Message);
        Assert.Equal(0.1234m, parsed.CostUsd);
        Assert.Equal(new TokenUsage(12 + 3000 + 20000, 20000, 3000, 450, 0), parsed.Tokens);
    }

    /// <summary>What the CLI printed on 2026-12-22 with an expired login (exit code 1, no tokens).</summary>
    [Fact]
    public void An_expired_login_is_an_auth_failure_and_an_answer_that_quotes_it_is_not()
    {
        const string said = "Login expired · Run /login to sign in again, or re-authenticate your Anthropic profile";

        var reason = ClaudeWorker.FailureOf(new ClaudeWorkerOutput(true, said, null, 0m));

        Assert.Equal(WorkerFailures.ClaudeLoginExpired, reason);
        // The same refusal as a run without a terminal words it, on 2026-12-23.
        const string unattended = "Failed to authenticate: this login reached its time limit and cannot be renewed. Run `claude auth login` to sign in again";
        Assert.Equal(WorkerFailures.ClaudeLoginExpired, ClaudeWorker.FailureOf(new ClaudeWorkerOutput(true, unattended, null, 0m)));
        Assert.All([said, unattended, reason], text =>
        {
            Assert.Equal(FailureCategory.Auth, FailureCategoryClassifier.Classify(text));
            Assert.Equal(FailureClass.ProviderAuthOrBilling, FailureClassifier.Classify(text).Class);
        });
        var used = new TokenUsage(10, 0, 0, 5, 0);
        Assert.Null(ClaudeWorker.FailureOf(new ClaudeWorkerOutput(false, said, used, 0m)));
    }

    [Fact]
    public void Without_an_error_only_a_short_notice_that_used_no_tokens_is_an_expired_login()
    {
        const string said = "Not logged in · Please run /login";
        var none = new TokenUsage(0, 0, 0, 0, 0);

        Assert.Equal(WorkerFailures.ClaudeLoginExpired, ClaudeWorker.FailureOf(new ClaudeWorkerOutput(false, said, null, null)));
        Assert.Equal(WorkerFailures.ClaudeLoginExpired, ClaudeWorker.FailureOf(new ClaudeWorkerOutput(false, said, none, null)));
        Assert.Null(ClaudeWorker.FailureOf(new ClaudeWorkerOutput(false, said + new string('.', 300), none, null)));
        Assert.Null(ClaudeWorker.FailureOf(
            new ClaudeWorkerOutput(false, "I documented when to run /login.", new TokenUsage(900, 0, 0, 40, 0), null)));
    }

    [Fact]
    public void Error_result_is_flagged()
    {
        var parsed = ClaudeWorker.Parse("""{"type":"result","is_error":true,"result":"boom","total_cost_usd":0.01}""");

        Assert.True(parsed.IsError);
        Assert.Equal("boom", parsed.Message);
        Assert.Equal(0.01m, parsed.CostUsd);
        Assert.Null(parsed.Tokens);
    }

    [Fact]
    public void Non_json_output_is_an_error_and_does_not_throw()
    {
        var parsed = ClaudeWorker.Parse("not json at all", "stderr detail");

        Assert.True(parsed.IsError);
        Assert.Contains("stderr detail", parsed.Message);
    }

    [Fact]
    public void Json_is_found_after_leading_noise()
    {
        var parsed = ClaudeWorker.Parse("warning: something\n" + File.ReadAllText(FixturePath));

        Assert.False(parsed.IsError);
        Assert.Equal(0.1234m, parsed.CostUsd);
    }

    [Fact]
    public void Arguments_are_edit_only_and_confined_to_the_worktree()
    {
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { Model = "sonnet", Lean = true }, "/work/tree");

        Assert.Equal("-p", args[0]);
        Assert.Equal("stream-json", ValueAfter(args, "--output-format"));
        Assert.Contains("--verbose", args);
        Assert.Equal("acceptEdits", ValueAfter(args, "--permission-mode"));
        Assert.Contains("--restricted", args);
        Assert.Equal("Read,Edit,Write,Glob,Grep", ValueAfter(args, "--tools"));
        Assert.Contains("Bash", ValueAfter(args, "--disallowedTools").Split(','));
        Assert.Equal("/work/tree", ValueAfter(args, "--add-dir"));
        Assert.Contains("--no-session-persistence", args);
        Assert.Contains("--safe-mode", args);
        Assert.Equal("sonnet", ValueAfter(args, "--model"));
    }

    [Fact]
    public void Non_lean_omits_safe_mode_and_blank_model_omits_model()
    {
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { Model = " ", Lean = false }, "/w");

        Assert.DoesNotContain("--safe-mode", args);
        Assert.DoesNotContain("--model", args);
    }

    [Fact]
    public void Request_settings_override_the_configured_model_and_add_effort()
    {
        var args = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { Model = "sonnet" }, "/w", new WorkerSettings("opus", "high"));

        Assert.Equal("opus", ValueAfter(args, "--model"));
        Assert.Equal("high", ValueAfter(args, "--effort"));
        Assert.Single(args, a => a == "--model");
    }

    [Fact]
    public void Empty_settings_keep_the_configured_model_and_omit_effort()
    {
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { Model = "sonnet" }, "/w", new WorkerSettings());

        Assert.Equal("sonnet", ValueAfter(args, "--model"));
        Assert.DoesNotContain("--effort", args);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("opus", "low")]
    public void Read_only_arguments_have_no_editing_tools(string? model, string? effort)
    {
        var args = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions(), "/w", new WorkerSettings(model, effort), readOnly: true);

        Assert.Equal("Read,Glob,Grep", ValueAfter(args, "--tools"));
        Assert.DoesNotContain("--permission-mode", args);
        Assert.DoesNotContain("acceptEdits", args);
        Assert.Contains("--restricted", args);
        Assert.Equal("/w", ValueAfter(args, "--add-dir"));
        Assert.Equal(effort is not null, args.Contains("--effort"));
    }

    [Fact]
    public void Chat_mode_forces_read_only_tools_even_with_edit_settings()
    {
        var args = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions(), "/w", new WorkerSettings(Model: "sonnet", ChatMode: true));

        Assert.Equal("Read,Glob,Grep", ValueAfter(args, "--tools"));
        Assert.DoesNotContain("--permission-mode", args);
        Assert.DoesNotContain("acceptEdits", args);
        Assert.Equal("sonnet", ValueAfter(args, "--model"));
    }

    [Fact]
    public void A_chat_that_asks_for_nothing_runs_cheap_and_with_a_short_system_prompt()
    {
        var chat = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(ChatMode: true, NoFiles: true));
        Assert.Equal("haiku", ValueAfter(chat, "--model"));
        Assert.Equal("low", ValueAfter(chat, "--effort"));
        Assert.Equal(WorkerPrompts.ChatSystem, ValueAfter(chat, "--system-prompt"));
        // No folder: nothing to read.
        Assert.Equal("", ValueAfter(chat, "--tools"));

        var asked = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings("opus", "high", ChatMode: true));
        Assert.Equal("opus", ValueAfter(asked, "--model"));
        Assert.Equal("high", ValueAfter(asked, "--effort"));

        // A question about a repository is no chat.
        var question = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(), readOnly: true);
        Assert.Equal("sonnet", ValueAfter(question, "--model"));
        Assert.DoesNotContain("--effort", question);
        Assert.DoesNotContain("--system-prompt", question);
    }

    [Fact]
    public void Mcp_servers_add_a_config_and_allow_only_their_tools()
    {
        var servers = new ResolvedMcpServer[]
        {
            new("figma", "http", Url: "https://mcp.figma.com/mcp", Trusted: true),
            new("local", "stdio", Command: "node", Args: ["server.js"], ReadTools: ["list"]),
        };
        var settings = new WorkerSettings(Model: "sonnet", McpServers: servers, ChatMode: true,
            McpApproval: new McpApprovalEndpoint("http://127.0.0.1:5317/mcp-approval", "secret"));
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", settings, mcpConfigPath: "/tmp/mcp.json");

        Assert.Equal("/tmp/mcp.json", ValueAfter(args, "--mcp-config"));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("mcp__local__list", ValueAfter(args, "--allowedTools"));
        Assert.DoesNotContain("--permission-prompt-tool", args);
        var edit = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", settings with { ChatMode = false }, mcpConfigPath: "/tmp/mcp.json");
        Assert.Equal("mcp__figma__*,mcp__local__list", ValueAfter(edit, "--allowedTools"));
        Assert.Equal("mcp__capataz_approval__approve", ValueAfter(edit, "--permission-prompt-tool"));
        Assert.Equal("Read,Glob,Grep", ValueAfter(args, "--tools"));
        // --safe-mode would switch the MCP servers off.
        Assert.DoesNotContain("--safe-mode", args);
        // The user's hooks stay out all the same.
        Assert.Equal("", ValueAfter(args, "--setting-sources"));
        // The secret goes in the config file, never in the command line.
        Assert.DoesNotContain(args, a => a.Contains("secret", StringComparison.Ordinal));
    }

    /// <summary>The project's settings carry its hooks, which --safe-mode keeps out of a run without MCP.</summary>
    [Fact]
    public void The_capataz_server_alone_loads_no_settings_of_the_repository()
    {
        var capataz = new ResolvedMcpServer(McpAccess.CapatazServer, "stdio", Command: "capataz", Args: ["mcp"], Trusted: true);
        string SourcesFor(params ResolvedMcpServer[] servers) => ValueAfter(ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions(), "/w", new WorkerSettings(McpServers: servers), mcpConfigPath: "/tmp/mcp.json"), "--setting-sources")!;

        Assert.Equal("", SourcesFor(capataz));
        Assert.Equal("project", SourcesFor(capataz, new ResolvedMcpServer("mail", "http", Url: "https://mail.test")));
    }

    [Fact]
    public void Without_an_approval_server_nothing_else_is_allowed()
    {
        var settings = new WorkerSettings(McpServers: [new ResolvedMcpServer("mail", "http", Url: "https://mail.test")], ChatMode: true);
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", settings, mcpConfigPath: "/tmp/mcp.json");

        Assert.DoesNotContain("--allowedTools", args);
        Assert.DoesNotContain("--permission-prompt-tool", args);
    }

    [Fact]
    public void The_approval_server_goes_in_the_mcp_config_with_a_long_timeout()
    {
        var json = ClaudeWorker.BuildMcpConfigJson(
            [new ResolvedMcpServer("mail", "http", Url: "https://mail.test")],
            new McpApprovalEndpoint("http://127.0.0.1:5317/mcp-approval", "secret"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var approval = doc.RootElement.GetProperty("mcpServers").GetProperty("capataz_approval");
        Assert.Equal("http", approval.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:5317/mcp-approval", approval.GetProperty("url").GetString());
        Assert.Equal(660_000, approval.GetProperty("timeout").GetInt64());
        Assert.Equal("Bearer secret", approval.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void Mcp_config_serializes_remote_and_stdio_servers()
    {
        var json = ClaudeWorker.BuildMcpConfigJson(
        [
            new ResolvedMcpServer("figma", "http", Url: "https://mcp.figma.com/mcp", Headers: new Dictionary<string, string> { ["X-Api-Key"] = "k" }),
            new ResolvedMcpServer("local", "stdio", Command: "node", Args: ["server.js"], Env: new Dictionary<string, string> { ["TOKEN"] = "t" }),
            new ResolvedMcpServer("bare", "sse", Url: "https://example.test/sse"),
        ]);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement.GetProperty("mcpServers");

        var figma = root.GetProperty("figma");
        Assert.Equal("http", figma.GetProperty("type").GetString());
        Assert.Equal("https://mcp.figma.com/mcp", figma.GetProperty("url").GetString());
        Assert.Equal("k", figma.GetProperty("headers").GetProperty("X-Api-Key").GetString());

        var local = root.GetProperty("local");
        Assert.Equal("node", local.GetProperty("command").GetString());
        Assert.Equal("server.js", local.GetProperty("args")[0].GetString());
        Assert.Equal("t", local.GetProperty("env").GetProperty("TOKEN").GetString());

        var bare = root.GetProperty("bare");
        Assert.Equal("sse", bare.GetProperty("type").GetString());
        Assert.False(bare.TryGetProperty("headers", out _));
    }

    [Fact]
    public void The_capataz_server_waits_longer_for_the_answer_of_the_caller()
    {
        var json = ClaudeWorker.BuildMcpConfigJson(
        [
            new ResolvedMcpServer("capataz", "stdio", Command: "capataz", Args: ["mcp"]),
            new ResolvedMcpServer("local", "stdio", Command: "node"),
        ]);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement.GetProperty("mcpServers");

        Assert.Equal(660_000, root.GetProperty("capataz").GetProperty("timeout").GetInt64());
        Assert.False(root.GetProperty("local").TryGetProperty("timeout", out _));
    }

    [Fact]
    public void Worker_is_named_claude()
    {
        Assert.Equal("claude", Build.ClaudeWorker(new ClaudeWorkerOptions()).Name);
    }

    [Fact]
    public void Max_budget_is_passed_only_when_configured()
    {
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { MaxBudgetUsd = 0.75m }, "/w");
        Assert.Equal("0.75", ValueAfter(args, "--max-budget-usd"));

        Assert.DoesNotContain("--max-budget-usd", ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w"));
        Assert.DoesNotContain("--max-budget-usd", ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { MaxBudgetUsd = 0m }, "/w"));
    }

    private const string BudgetResult =
        """{"type":"result","subtype":"error_max_budget_usd","is_error":true,"num_turns":4,"total_cost_usd":0.81,"errors":["Reached maximum budget ($0.75)"],"usage":{"input_tokens":10,"output_tokens":5}}""";

    [Fact]
    public void A_budget_stop_is_a_step_limit_not_a_billing_failure()
    {
        var parsed = ClaudeWorker.Parse(BudgetResult);

        Assert.True(parsed.IsError);
        Assert.True(parsed.BudgetHit);
        Assert.Equal(0.81m, parsed.CostUsd);
        Assert.StartsWith(ClaudeWorker.BudgetCapMessage, parsed.Message);
        Assert.Contains("Reached maximum budget ($0.75)", parsed.Message);

        // Whatever form the text takes, it is the run's own limit: no health penalty, no quota circuit.
        foreach (var text in new[] { parsed.Message!, "Error: Exceeded USD budget (0.75)", "subtype error_max_budget_usd",
                     $"{WorkerFailures.MaxSteps}: {parsed.Message}" })
        {
            var c = FailureClassifier.Classify(text).Class;
            Assert.Equal(FailureClass.StuckOrMaxSteps, c);
            Assert.False(FailureClassifier.PunishesHealth(c));
        }
        Assert.False(ClaudeWorker.Parse("""{"type":"result","is_error":true,"result":"boom"}""").BudgetHit);
    }

    [Fact]
    public async Task A_run_reports_the_budget_stop_and_its_quota_delta()
    {
        using var dir = new Capataz.Tests.Support.TempDir("capataz-claude-worker");
        var stream = string.Join('\n',
            RateLimitLine(0.40, 0.10),
            """{"type":"assistant","message":{"content":[]}}""",
            RateLimitLine(0.42, 0.11),
            BudgetResult) + "\n";
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), stream);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho %*> \"%~dp0args.txt\"\r\nmore > \"%~dp0stdin.txt\"\r\ntype \"%~dp0out.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\ncat \"$d/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var telemetry = new RateLimitTelemetry();
        var before = DateTimeOffset.UtcNow.AddMinutes(-3);
        telemetry.Report(new RateLimitSnapshot("claude", 0.38, 0.09, null, null, before));
        var worker = Build.ClaudeWorker(new ClaudeWorkerOptions { Executable = exe, MaxBudgetUsd = 0.75m }, telemetry);

        var result = await worker.RunAsync(dir.Path, "do it", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Contains("--max-budget-usd 0.75", File.ReadAllText(Path.Combine(dir.Path, "args.txt")));
        Assert.True(result.StepLimitHit);
        Assert.NotEqual(0, result.ExitCode);
        var q = Assert.IsType<QuotaDelta>(result.Quota);
        Assert.Equal(("claude", 0.38, 0.42, 0.09, 0.11, before, 0), (q.Source, q.FiveHourBefore, q.FiveHourAfter, q.SevenDayBefore, q.SevenDayAfter, q.BeforeAt, q.Concurrent));
        Assert.Equal(0.42, telemetry.Latest("claude")?.FiveHourUtilization);

        // A second run whose stream has no reading records no delta.
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), """{"type":"result","is_error":false,"result":"ok"}""" + "\n");
        var plain = await worker.RunAsync(dir.Path, "do it", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, CancellationToken.None);
        Assert.Null(plain.Quota);
        Assert.False(plain.StepLimitHit);
    }

    [Fact]
    public void Session_is_kept_and_forked_only_when_asked_and_enabled()
    {
        var resume = new WorkerSettings(ResumeSession: "abc", KeepSession: true);
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", resume);
        Assert.DoesNotContain("--no-session-persistence", args);
        Assert.Equal("abc", ValueAfter(args, "--resume"));
        Assert.Contains("--fork-session", args);

        var fresh = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(KeepSession: true));
        Assert.DoesNotContain("--no-session-persistence", fresh);
        Assert.DoesNotContain("--resume", fresh);
        Assert.DoesNotContain("--fork-session", fresh);

        var plain = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w");
        Assert.Equal(plain, ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(ResumeSession: "abc")));
        Assert.Equal(plain, ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { ResumeSessions = false }, "/w", resume));
        Assert.Contains("--no-session-persistence", plain);
    }

    [Fact]
    public async Task The_second_round_resumes_the_session_of_the_first()
    {
        using var dir = new TempDir("capataz-claude-resume");
        const string result = "{\"type\":\"result\",\"is_error\":false,\"result\":\"ok\",\"session_id\":\"s-1\"}";
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe,
                $"@echo off\r\necho %*>>\"%~dp0args.txt\"\r\nmore >>\"%~dp0stdin.txt\"\r\necho {result}\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe,
                $"#!/bin/sh\necho \"$@\" >>\"$(dirname \"$0\")/args.txt\"\ncat >>\"$(dirname \"$0\")/stdin.txt\"\necho '{result}'\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var work = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        // The shell script of other systems could be kept alive; this test is about one process per round.
        var worker = Build.ClaudeWorker(new ClaudeWorkerOptions { Executable = exe, LiveSessions = false });
        var kept = new WorkerSettings(KeepSession: true);
        Task<WorkerResult> Run(string prompt, WorkerSettings settings) => worker.RunAsync(
            work, prompt, TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, CancellationToken.None, settings);

        Assert.True(worker.CanResume(kept));
        var first = await Run("Fix the slug", kept);
        await Run("The build failed", kept with { ResumeSession = first.SessionId });

        var runs = (await File.ReadAllLinesAsync(Path.Combine(dir.Path, "args.txt"))).Select(l => l.Replace("\"", "")).ToArray();
        Assert.DoesNotContain("--resume", runs[0]);
        Assert.Contains("--resume s-1 --fork-session", runs[1]);
        Assert.Contains("The build failed", await File.ReadAllTextAsync(Path.Combine(dir.Path, "stdin.txt")));
    }

    [Fact]
    public async Task A_resumed_run_costs_only_what_it_added_to_the_session()
    {
        using var dir = new TempDir("capataz-claude-resume-cost");
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nmore > \"%~dp0stdin.txt\"\r\ntype \"%~dp0out.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\ncat > /dev/null\ncat \"$(dirname \"$0\")/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var worker = Build.ClaudeWorker(new ClaudeWorkerOptions { Executable = exe, LiveSessions = false });

        async Task<decimal?> Cost(string? resume, string session, string total)
        {
            await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"),
                $$"""{"type":"result","is_error":false,"result":"ok","session_id":"{{session}}","total_cost_usd":{{total}}}""" + "\n");
            var result = await worker.RunAsync(dir.Path, "do it", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask,
                CancellationToken.None, new WorkerSettings(KeepSession: true, ResumeSession: resume));
            return result.EstimatedCostUsd;
        }

        Assert.Equal(0.50m, await Cost(null, "parent", "0.50"));
        Assert.Equal(0.20m, await Cost("parent", "fork-1", "0.70"));
        Assert.Equal(0.30m, await Cost("parent", "fork-2", "0.80"));
        Assert.Equal(0.70m, await Cost("unknown", "fork-3", "0.70"));
    }

    [Fact]
    public void Parse_reads_the_session_id()
    {
        Assert.Equal("s-1", ClaudeWorker.Parse("""{"type":"result","is_error":false,"result":"ok","session_id":"s-1"}""").SessionId);
        Assert.Null(ClaudeWorker.Parse("""{"type":"result","is_error":false,"result":"ok"}""").SessionId);
    }

    [Fact]
    public void Detects_compaction_and_an_unusable_session()
    {
        Assert.True(ClaudeWorker.IsSessionCompacted("{\"type\":\"system\",\"subtype\":\"compact_boundary\"}\r\n"));
        Assert.False(ClaudeWorker.IsSessionCompacted("""{"type":"assistant","text":"compact_boundary"}"""));

        Assert.True(ClaudeWorker.IsSessionUnusable("", "No conversation found with session ID: abc"));
        Assert.True(ClaudeWorker.IsSessionUnusable("""{"type":"result","is_error":true,"result":"This session was started with another account"}"""));
        Assert.False(ClaudeWorker.IsSessionUnusable("""{"type":"result","is_error":true,"result":"boom"}""", ""));
        Assert.False(ClaudeWorker.IsSessionUnusable("""{"type":"user","message":{"content":[{"type":"tool_result","content":"session not found"}]}}"""));
    }

    private static string RateLimitLine(double five, double seven) =>
        "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\",\"unifiedWindows\":{\"five_hour\":{\"utilization\":"
        + five.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"resetsAt\":1796789400},\"seven_day\":{\"utilization\":"
        + seven.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"resetsAt\":1797343200}}}}";

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == flag) return args[i + 1];
        throw new Xunit.Sdk.XunitException($"{flag} not found");
    }
}
