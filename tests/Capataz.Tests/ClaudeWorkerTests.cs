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
    public void Worker_is_named_claude()
    {
        Assert.Equal("claude", new ClaudeWorker(new ClaudeWorkerOptions()).Name);
    }

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == flag) return args[i + 1];
        throw new Xunit.Sdk.XunitException($"{flag} not found");
    }
}
