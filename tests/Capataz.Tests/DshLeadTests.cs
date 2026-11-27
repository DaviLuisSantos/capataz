using System.Text.Json;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class DshLeadTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    private static string Events(string finalText) =>
        "{\"type\":\"session\",\"sessionId\":\"s1\"}\n" +
        "{\"type\":\"status\",\"phase\":\"step_end\",\"usage\":{\"inputTokens\":1000,\"cacheReadTokens\":400,\"outputTokens\":200}}\n" +
        "{\"type\":\"status\",\"phase\":\"step_end\",\"usage\":{\"inputTokens\":500,\"cacheReadTokens\":0,\"outputTokens\":100}}\n" +
        JsonSerializer.Serialize(new { type = "final", reason = new { kind = "completed" }, text = finalText }) + "\n";

    /// <summary>Fake dsh: records args, stdin and the --patch file, then prints the events.</summary>
    private static async Task<string> WriteFake(TempDir dir, string events)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "events.jsonl"), events);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-dsh.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\nset \"D=%~dp0\"\r\necho %*> \"%D%args.txt\"\r\nmore > \"%D%stdin.txt\"\r\n" +
                ":loop\r\nif \"%~1\"==\"\" goto done\r\n" +
                "if \"%~1\"==\"--patch\" copy /y \"%~2\" \"%D%patch.yml\" >nul\r\n" +
                "shift\r\ngoto loop\r\n:done\r\ntype \"%D%events.jsonl\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-dsh.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\n" +
                "while [ $# -gt 0 ]; do\n  if [ \"$1\" = \"--patch\" ]; then cp \"$2\" \"$d/patch.yml\"; fi\n  shift\ndone\ncat \"$d/events.jsonl\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static LeadRequest Request(string repo, string? model = null) =>
        new(repo, "Add a Slug.Truncate method", ["dsh", "codex"], "dotnet build", null) { Model = model };

    private static DshLead Lead(string exe) =>
        new(new DshLeadOptions { Executable = exe, Model = "deepseek-v4-pro", TimeoutSeconds = 30 });

    [Fact]
    public async Task Runs_read_only_on_the_configured_model_and_parses_the_plan()
    {
        using var dir = new TempDir("capataz-dshlead");
        var exe = await WriteFake(dir, Events(PlanJson));
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var result = await Lead(exe).PlanAsync(Request(repo), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("T1", Assert.Single(result.Plan!.Subtasks).Id);
        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--profile headless", args);
        Assert.Contains("--permission-mode read-only", args);
        Assert.Contains("--approval-policy never", args);
        Assert.DoesNotContain("--add-dir", args);
        Assert.Contains("model: deepseek-v4-pro", File.ReadAllText(Path.Combine(dir.Path, "patch.yml")));
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("Slug.Truncate", stdin);
        Assert.Contains("\"subtasks\"", stdin);
    }

    [Fact]
    public async Task Reports_usage_cost_steps_and_provider()
    {
        using var dir = new TempDir("capataz-dshlead");
        var exe = await WriteFake(dir, Events(PlanJson));
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var u = (await Lead(exe).PlanAsync(Request(repo), CancellationToken.None)).Usage;

        Assert.Equal("dsh", u.Provider);
        Assert.Equal("deepseek-v4-pro", u.Model);
        Assert.Equal(2, u.Turns);
        Assert.Equal(1900, u.Tokens!.InputTokens);
        Assert.Equal(400, u.Tokens.CachedInputTokens);
        Assert.Equal(300, u.Tokens.OutputTokens);
        Assert.True(u.CostUsd > 0m);
    }

    [Fact]
    public async Task Ignores_a_claude_escalation_model()
    {
        using var dir = new TempDir("capataz-dshlead");
        var exe = await WriteFake(dir, Events(PlanJson));
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var result = await Lead(exe).PlanAsync(Request(repo, model: "opus"), CancellationToken.None);

        Assert.Equal("deepseek-v4-pro", result.Usage.Model);
        Assert.Contains("model: deepseek-v4-pro", File.ReadAllText(Path.Combine(dir.Path, "patch.yml")));
    }

    [Fact]
    public async Task Accepts_a_plan_wrapped_in_prose_and_fences()
    {
        using var dir = new TempDir("capataz-dshlead");
        var exe = await WriteFake(dir, Events("Here is the plan:\n```json\n" + PlanJson + "\n```"));
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var result = await Lead(exe).PlanAsync(Request(repo), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Single(result.Plan!.Subtasks);
    }

    [Fact]
    public async Task Rejects_an_answer_that_is_not_a_plan()
    {
        using var dir = new TempDir("capataz-dshlead");
        var exe = await WriteFake(dir, Events("I could not finish."));
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var result = await Lead(exe).PlanAsync(Request(repo), CancellationToken.None);

        Assert.Null(result.Plan);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Missing_executable_is_an_error()
    {
        using var dir = new TempDir("capataz-dshlead");
        var result = await new DshLead(new DshLeadOptions { Executable = "no-such-dsh-xyz" })
            .PlanAsync(Request(dir.Path), CancellationToken.None);
        Assert.Contains("not found", result.Error);
    }
}
