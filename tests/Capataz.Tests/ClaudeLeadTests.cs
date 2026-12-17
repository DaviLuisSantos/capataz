using Capataz.Core.Workers;
using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ClaudeLeadTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    private static string Envelope(string body) =>
        "{\"type\":\"result\",\"is_error\":false,\"duration_ms\":1234,\"total_cost_usd\":0.25," +
        "\"usage\":{\"input_tokens\":10,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":1000,\"output_tokens\":50}," +
        "\"modelUsage\":{\"claude-test\":{}}," + body + "}";

    private static async Task<string> WriteFake(TempDir dir, string output)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), output);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho %*> \"%~dp0args.txt\"\r\nmore > \"%~dp0stdin.txt\"\r\nset > \"%~dp0env.txt\"\r\ntype \"%~dp0out.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\nenv > \"$d/env.txt\"\ncat \"$d/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static LeadRequest Request(string repo, string? previousError = null) =>
        new(repo, "Add a Slug.Truncate method", ["dsh", "codex"], "dotnet build", previousError);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runs_the_cli_with_expected_args_stdin_and_no_api_key(bool lean)
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir, Envelope("\"structured_output\":" + PlanJson));
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        string[] leaked = ["ANTHROPIC_API_KEY", "CLAUDE_CODE_CAPATAZ_TEST"];
        var previous = leaked.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        foreach (var n in leaked)
            Environment.SetEnvironmentVariable(n, "should-not-leak");
        LeadResult result;
        try
        {
            var lead = new ClaudeLead(new LeadOptions { Executable = exe, Lean = lean, Model = "m-test", TimeoutSeconds = 30 });
            result = await lead.PlanAsync(Request(repo, "cycle A -> B"), CancellationToken.None);
        }
        finally
        {
            foreach (var (n, v) in previous)
                Environment.SetEnvironmentVariable(n, v);
        }

        Assert.Null(result.Error);
        Assert.Equal("T1", Assert.Single(result.Plan!.Subtasks).Id);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("-p", args);
        Assert.Contains("--output-format", args);
        Assert.Contains("--permission-mode", args);
        Assert.Contains("plan", args);
        Assert.Contains("--json-schema", args);
        Assert.Contains("--disallowedTools Edit,Write,NotebookEdit,Bash", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.Contains("--model", args);
        Assert.Contains("m-test", args);
        Assert.Equal(lean, args.Contains("--safe-mode"));
        Assert.Contains("--effort low", args);
        Assert.Contains("--max-turns 15", args);
        Assert.Contains("--exclude-dynamic-system-prompt-sections", args);
        Assert.Contains("--max-budget-usd 2.00", args);

        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("Add a Slug.Truncate method", stdin);
        Assert.Contains("cycle A -> B", stdin);
        var env = File.ReadAllText(Path.Combine(dir.Path, "env.txt"));
        Assert.DoesNotContain("ANTHROPIC_API_KEY", env);
        Assert.DoesNotContain("CLAUDE_CODE_CAPATAZ_TEST", env);
    }

    [Fact]
    public async Task Request_model_overrides_options_model()
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir, Envelope("\"structured_output\":" + PlanJson));
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, Model = "sonnet", MaxTurns = 0, Effort = null, TimeoutSeconds = 30 });
        var result = await lead.PlanAsync(Request(dir.Path) with { Model = "opus" }, CancellationToken.None);

        Assert.Null(result.Error);
        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--model opus", args);
        Assert.DoesNotContain("--max-turns", args);
        Assert.DoesNotContain("--effort", args);
    }

    [Theory]
    [InlineData("0.5", "--max-budget-usd 0.5")]
    [InlineData("0", null)]
    [InlineData(null, null)]
    [Trait("Category", "Slow")]
    public async Task The_budget_cap_is_passed_only_when_positive(string? budget, string? expected)
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir, Envelope("\"structured_output\":" + PlanJson));
        var options = new LeadOptions
        {
            Executable = exe, TimeoutSeconds = 30,
            MaxBudgetUsd = budget is null ? null : decimal.Parse(budget, System.Globalization.CultureInfo.InvariantCulture),
        };
        await new ClaudeLead(options).PlanAsync(Request(dir.Path), CancellationToken.None);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        if (expected is null) Assert.DoesNotContain("--max-budget-usd", args);
        else Assert.Contains(expected, args);
    }

    [Fact]
    public void The_default_budget_cap_is_above_any_normal_plan()
    {
        // Plans cost US$ 0.05 to 0.50 on Sonnet (docs/PLANO.md) and about twice that on the escalation model.
        Assert.True(new LeadOptions().MaxBudgetUsd >= 1.00m);
    }

    [Fact]
    public void Hitting_the_budget_cap_is_a_clear_error()
    {
        var r = ClaudeLead.Parse(Envelope("\"subtype\":\"error_max_budget_usd\",\"is_error\":true"), 0, "", 10, false);
        Assert.Null(r.Plan);
        Assert.Contains("MaxBudgetUsd", r.Error);
        Assert.False(r.HitMaxTurns);
    }

    [Fact]
    public async Task A_full_model_id_is_passed_as_is()
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir, Envelope("\"structured_output\":" + PlanJson));
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, Model = "claude-sonnet-5-5", TimeoutSeconds = 30 });
        var result = await lead.PlanAsync(Request(dir.Path), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Contains("--model claude-sonnet-5-5", File.ReadAllText(Path.Combine(dir.Path, "args.txt")));
        Assert.Equal("anthropic", Core.Workers.ModelFamilies.FromModel("claude-sonnet-5-5"));
        Assert.Equal("anthropic", Core.Workers.ModelFamilies.FromModel("fable"));
    }

    [Fact]
    public void ProtectedPaths_appear_in_job_part_only_when_present()
    {
        var req = Request("r");
        Assert.DoesNotContain("Protected paths", LeadPrompt.Build(req));
        Assert.DoesNotContain("Protected paths", LeadPrompt.Build(req with { ProtectedPaths = [] }));

        var with = req with { ProtectedPaths = ["CI: .github/workflows/"] };
        Assert.Contains("Protected paths: workers cannot change these files", LeadPrompt.JobPart(with));
        Assert.Contains("- CI: .github/workflows/", LeadPrompt.JobPart(with));
        Assert.Equal(LeadPrompt.StablePrefix(req), LeadPrompt.StablePrefix(with));
    }

    [Fact]
    public void The_out_of_turns_prompt_ends_with_the_instruction_to_answer_now()
    {
        var p = LeadPrompt.Build(Request("r", "should not matter") with { OutOfTurns = true });
        Assert.EndsWith(LeadPrompt.OutOfTurnsInstruction, p.TrimEnd());
        Assert.DoesNotContain(LeadPrompt.OutOfTurnsInstruction, LeadPrompt.Build(Request("r")));
    }

    [Fact]
    public void Parses_the_cache_write_split()
    {
        var output = "{\"type\":\"result\",\"is_error\":false,\"structured_output\":" + PlanJson + "," +
            "\"usage\":{\"input_tokens\":10,\"cache_creation_input_tokens\":300,\"cache_read_input_tokens\":1000,\"output_tokens\":50," +
            "\"cache_creation\":{\"ephemeral_5m_input_tokens\":100,\"ephemeral_1h_input_tokens\":200}}}";
        var r = ClaudeLead.Parse(output, 0, "", 10, false);
        Assert.Equal(new Core.Workers.TokenUsage(1310, 1000, 300, 50, 0, 100, 200), r.Usage.Tokens);
    }

    [Fact]
    public void Parses_num_turns_and_provider()
    {
        var r = ClaudeLead.Parse(Envelope("\"num_turns\":7,\"structured_output\":" + PlanJson), 0, "", 10, false);
        Assert.Null(r.Error);
        Assert.Equal(7, r.Usage.Turns);
        Assert.Equal("claude", r.Usage.Provider);
    }

    [Fact]
    public void Max_turns_subtype_is_a_clear_error()
    {
        var r = ClaudeLead.Parse(Envelope("\"subtype\":\"error_max_turns\",\"num_turns\":30"), 0, "", 10, false);
        Assert.Null(r.Plan);
        Assert.Contains("max turns", r.Error);
        Assert.True(r.HitMaxTurns);
        Assert.Equal(30, r.Usage.Turns);
    }

    [Fact]
    public void Prompt_includes_repo_map_and_prior_failure()
    {
        var req = Request("r") with { RepoMap = "src/A.cs\nsrc/B.cs", PriorFailure = "build broke" };
        var p = LeadPrompt.Build(req);
        Assert.Contains("Repository map (files at the base commit)", p);
        Assert.Contains("src/B.cs", p);
        Assert.Contains("A direct attempt without a plan already failed", p);
        Assert.Contains("build broke", p);
        Assert.DoesNotContain("Repository map", LeadPrompt.Build(Request("r")));
    }

    [Fact]
    public void Claude_environment_strips_proxy_and_model_vars()
    {
        var env = new System.Collections.Hashtable
        {
            ["ANTHROPIC_AUTH_TOKEN"] = "a", ["ANTHROPIC_BASE_URL"] = "u", ["ANTHROPIC_MODEL"] = "m", ["PATH"] = "p",
        };
        Assert.Equal(["ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_MODEL"], ClaudeEnvironment.PresentInEnvironment(env).Order());
    }

    [Fact]
    public void Claude_environment_strips_api_key_and_session_vars_but_keeps_the_oauth_token()
    {
        var env = new System.Collections.Hashtable
        {
            ["ANTHROPIC_API_KEY"] = "k",
            ["CLAUDE_CODE_ENTRYPOINT"] = "cli",
            ["CLAUDE_CODE_OAUTH_TOKEN"] = "t",
            ["PATH"] = "p",
        };

        var stripped = ClaudeEnvironment.Stripped(env);
        Assert.Contains("CLAUDE_CODE_ENTRYPOINT", stripped);
        Assert.Contains("CLAUDECODE", stripped);
        Assert.DoesNotContain("CLAUDE_CODE_OAUTH_TOKEN", stripped);
        Assert.DoesNotContain("PATH", stripped);
        Assert.Equal(["ANTHROPIC_API_KEY", "CLAUDE_CODE_ENTRYPOINT"], ClaudeEnvironment.PresentInEnvironment(env).Order());
    }

    [Fact]
    public async Task Parses_structured_output_and_usage()
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir, Envelope("\"structured_output\":" + PlanJson));
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, TimeoutSeconds = 30 });
        var result = await lead.PlanAsync(Request(dir.Path), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(0.25m, result.Usage.CostUsd);
        Assert.Equal("claude-test", result.Usage.Model);
        Assert.Equal(1234, result.Usage.DurationMs);
        Assert.Equal(new Core.Workers.TokenUsage(1110, 1000, 100, 50, 0), result.Usage.Tokens);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_lead_usage_carries_the_quota_delta_of_its_call()
    {
        using var dir = new TempDir("capataz-lead");
        var stream = string.Join('\n', RateLimitLine(0.30, 0.05), RateLimitLine(0.33, 0.06), Envelope("\"structured_output\":" + PlanJson)) + "\n";
        var exe = await WriteFake(dir, stream);
        var telemetry = new Capataz.Core.Budget.RateLimitTelemetry();
        var before = DateTimeOffset.UtcNow.AddMinutes(-2);
        telemetry.Report(new Capataz.Core.Budget.RateLimitSnapshot("claude", 0.28, 0.04, null, null, before));
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, TimeoutSeconds = 30 }, telemetry);

        var result = await lead.PlanAsync(Request(dir.Path), CancellationToken.None);

        Assert.Null(result.Error);
        var q = Assert.IsType<Capataz.Core.Budget.QuotaDelta>(result.Usage.Quota);
        Assert.Equal(("claude", 0.28, 0.33, 0.04, 0.06, before), (q.Source, q.FiveHourBefore, q.FiveHourAfter, q.SevenDayBefore, q.SevenDayAfter, q.BeforeAt));
        Assert.Equal(0.33, telemetry.Latest("claude")?.FiveHourUtilization);

        // A stream without a reading leaves no delta.
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), Envelope("\"structured_output\":" + PlanJson) + "\n");
        Assert.Null((await lead.PlanAsync(Request(dir.Path), CancellationToken.None)).Usage.Quota);
    }

    private static string RateLimitLine(double five, double seven) =>
        "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\",\"unifiedWindows\":{\"five_hour\":{\"utilization\":"
        + five.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"resetsAt\":1796789400},\"seven_day\":{\"utilization\":"
        + seven.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"resetsAt\":1797343200}}}}";

    [Fact]
    public async Task Parses_fenced_result_string()
    {
        using var dir = new TempDir("capataz-lead");
        var fenced = "```json\n" + PlanJson + "\n```";
        var exe = await WriteFake(dir, Envelope("\"result\":" + System.Text.Json.JsonSerializer.Serialize(fenced)));
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, TimeoutSeconds = 30 });
        var result = await lead.PlanAsync(Request(dir.Path), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("T1", Assert.Single(result.Plan!.Subtasks).Id);
    }

    [Fact]
    public void Unreadable_result_gives_error_without_plan()
    {
        var r = ClaudeLead.Parse(Envelope("\"result\":\"I could not do it\""), 0, "", 10, false);
        Assert.Null(r.Plan);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void Is_error_becomes_error_with_text()
    {
        var r = ClaudeLead.Parse("{\"is_error\":true,\"result\":\"rate limited\"}", 1, "", 10, false);
        Assert.Null(r.Plan);
        Assert.Contains("rate limited", r.Error);
    }

    [Fact]
    public void Schema_restricts_worker_to_the_allowed_list()
    {
        var schema = PlanSchema.For(["dsh", "codex"]);
        Assert.Contains("\"enum\":[\"dsh\",\"codex\"]", schema);
        Assert.DoesNotContain("enum", PlanSchema.Json);
    }

    [Fact]
    public void Parses_the_real_sample_usage_when_present()
    {
        var path = Path.Combine(Path.GetTempPath(), "capataz-m0", "claude-lead.json");
        if (!File.Exists(path))
            return;
        var r = ClaudeLead.Parse(File.ReadAllText(path), 0, "", 1, false);
        Assert.Equal(0.4947286m, r.Usage.CostUsd);
        Assert.Equal("claude-opus-5-5", r.Usage.Model);
        var tokens = r.Usage.Tokens!;
        Assert.Equal(new Core.Workers.TokenUsage(6 + 54658 + 103003, 103003, 54658, 1842, 0),
            tokens with { CacheWrite5mInputTokens = null, CacheWrite1hInputTokens = null });
        // The real output carries the 5m/1h split of the cache write; the two parts add up to it.
        if (tokens.CacheWrite5mInputTokens is { } w5 && tokens.CacheWrite1hInputTokens is { } w1)
            Assert.Equal(54658, w5 + w1);
    }
}
