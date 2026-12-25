using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ClaudeStreamTests
{
    private static string Stream => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "claude-stream.ndjson"));

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == flag) return args[i + 1];
        throw new Xunit.Sdk.XunitException($"{flag} not found");
    }

    [Fact]
    public void Worker_parses_the_result_line_of_the_stream()
    {
        var parsed = ClaudeWorker.Parse(Stream);

        Assert.False(parsed.IsError);
        Assert.StartsWith("I created `b.txt`", parsed.Message);
        Assert.Equal(0.01120476m, Math.Round(parsed.CostUsd!.Value, 8));
        // The real stream reports the cache write split: all of it with the 1-hour TTL.
        Assert.Equal(new TokenUsage(10 + 41575 + 247626, 247626, 41575, 825, 0, 0, 41575), parsed.Tokens);
    }

    [Fact]
    public void Lead_parses_the_result_line_of_the_stream()
    {
        var r = ClaudeLead.Parse(Stream, 0, "", 1, false);

        // The fixture is a worker run: no plan, but usage and model come from the result line.
        Assert.Null(r.Plan);
        Assert.Equal("claude-haiku-5-5", r.Usage.Model);
        Assert.Equal(5, r.Usage.Turns);
        // The real stream reports the cache write split: all of it with the 1-hour TTL.
        Assert.Equal(new TokenUsage(10 + 41575 + 247626, 247626, 41575, 825, 0, 0, 41575), r.Usage.Tokens);
    }

    [Fact]
    public void Lead_reads_structured_output_from_a_stream()
    {
        const string plan = "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\"" +
            ":\"ok\",\"worker\":\"dsh\"}]}";
        var output = "{\"type\":\"system\",\"subtype\":\"init\"}\n{\"type\":\"assistant\",\"message\":{}}\n" +
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"num_turns\":2,\"structured_output\":" + plan + "}\n";

        var r = ClaudeLead.Parse(output, 0, "", 1, false);

        Assert.Null(r.Error);
        Assert.Equal("T1", Assert.Single(r.Plan!.Subtasks).Id);
    }

    [Fact]
    public void Stream_without_result_line_is_an_error()
    {
        var cut = string.Join('\n', Stream.Split('\n').Where(l => !l.Contains("\"type\":\"result\"") && !l.Contains("\"type\": \"result\"")));

        var parsed = ClaudeWorker.Parse(cut);

        Assert.True(parsed.IsError);
    }

    [Fact]
    public void Rate_limit_event_becomes_a_snapshot()
    {
        var line = Stream.Split('\n').First(l => l.Contains("rate_limit_event"));

        var s = ClaudeWorker.ParseRateLimit(line);

        Assert.NotNull(s);
        Assert.Equal("claude", s.Source);
        Assert.Equal(0.26, s.FiveHourUtilization);
        Assert.Equal(0.06, s.SevenDayUtilization);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796789400), s.FiveHourResetsAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797343200), s.SevenDayResetsAt);
    }

    [Fact]
    public void Other_lines_are_not_rate_limit_snapshots()
    {
        Assert.Null(ClaudeWorker.ParseRateLimit("""{"type":"system","subtype":"init"}"""));
        Assert.Null(ClaudeWorker.ParseRateLimit("not json rate_limit_event"));
    }

    [Fact]
    public void Report_feeds_the_telemetry_with_every_line_of_the_stream()
    {
        var telemetry = new RateLimitTelemetry();
        foreach (var line in Stream.Split('\n')) ClaudeWorker.ReportRateLimit(telemetry, line);

        var s = telemetry.Latest("claude");
        Assert.NotNull(s);
        Assert.Equal(0.26, s.FiveHourUtilization);
        Assert.Equal(0.06, s.SevenDayUtilization);
    }

    [Fact]
    public void Stable_prefix_adds_flags_and_environment()
    {
        var args = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { StablePrefix = true }, "/w");
        Assert.Contains("--disable-slash-commands", args);
        Assert.Contains("--strict-mcp-config", args);

        var off = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { StablePrefix = false }, "/w");
        Assert.DoesNotContain("--disable-slash-commands", off);
        Assert.DoesNotContain("--strict-mcp-config", off);

        var on = ClaudeEnvironment.Overrides(new Dictionary<string, string>(), stablePrefix: true);
        Assert.Equal("1", on["CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS"]);
        Assert.Equal("1", on["CLAUDE_CODE_DISABLE_ATTACHMENTS"]);
        var plain = ClaudeEnvironment.Overrides(new Dictionary<string, string>());
        Assert.DoesNotContain("CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS", plain.Keys);
        Assert.Null(plain["ANTHROPIC_API_KEY"]);
        Assert.Null(plain["OPENAI_API_KEY"]);
        Assert.Equal("1", plain[WorkerEnvironment.WorkerFlag]);
    }

    [Fact]
    public void Fallback_model_and_max_turns_are_passed_only_when_configured()
    {
        var args = ClaudeWorker.BuildArguments(
            new ClaudeWorkerOptions { Model = "sonnet", FallbackModel = "haiku", MaxTurns = 12 }, "/w");
        Assert.Equal("haiku", ValueAfter(args, "--fallback-model"));
        Assert.Equal("12", ValueAfter(args, "--max-turns"));

        var none = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { Model = "sonnet" }, "/w");
        Assert.DoesNotContain("--fallback-model", none);
        Assert.DoesNotContain("--max-turns", none);

        var same = ClaudeWorker.BuildArguments(new ClaudeWorkerOptions { Model = "sonnet", FallbackModel = "sonnet" }, "/w");
        Assert.DoesNotContain("--fallback-model", same);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")]
    public async Task Lead_uses_stream_json_and_toggles_dynamic_sections(bool exclude)
    {
        using var dir = new TempDir("capataz-stream");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), Stream);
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
        var lead = Build.ClaudeLead(
            new LeadOptions { Executable = exe, ExcludeDynamicSections = exclude, FallbackModel = "haiku", TimeoutSeconds = 30 }, telemetry);

        await lead.PlanAsync(new LeadRequest(dir.Path, "do it", ["dsh"], "dotnet build", null), CancellationToken.None);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--output-format stream-json", args);
        Assert.Contains("--verbose", args);
        Assert.Contains("--fallback-model haiku", args);
        Assert.Equal(exclude, args.Contains("--exclude-dynamic-system-prompt-sections"));
        Assert.Equal(0.26, telemetry.Latest("claude")?.FiveHourUtilization);
    }
}
