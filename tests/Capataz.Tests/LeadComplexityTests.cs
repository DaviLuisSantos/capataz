using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class LeadComplexityTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    [Theory]
    [InlineData("complex", "opus", "high")]
    [InlineData("simple", "sonnet", "low")]
    [InlineData("trivial", "sonnet", "low")]
    [InlineData("moderate", "sonnet", "medium")]
    [InlineData("COMPLEX", "opus", "high")]
    public void Claude_lead_takes_the_tier_of_the_complexity(string complexity, string model, string effort)
    {
        var tier = JobRunner.ComplexityTier(new CapatazOptions(), "claude", complexity);
        Assert.NotNull(tier);
        Assert.Equal(model, tier!.Model);
        Assert.Equal(effort, tier.Effort);
    }

    [Theory]
    [InlineData("claude", null)]
    [InlineData("claude", "")]
    [InlineData("claude", "unknown")]
    [InlineData("codex", "complex")]
    [InlineData("gemini", "simple")]
    public void Without_complexity_or_for_another_lead_there_is_no_tier(string lead, string? complexity) =>
        Assert.Null(JobRunner.ComplexityTier(new CapatazOptions(), lead, complexity));

    [Fact]
    public async Task Request_effort_overrides_options_effort_in_the_args()
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir);
        var lead = Build.ClaudeLead(new LeadOptions { Executable = exe, Effort = "low", TimeoutSeconds = 30 });
        await lead.PlanAsync(Request(dir.Path) with { Effort = "high" }, CancellationToken.None);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--effort high", args);
        Assert.DoesNotContain("--effort low", args);
    }

    [Fact]
    public async Task Without_request_effort_the_options_effort_is_kept()
    {
        using var dir = new TempDir("capataz-lead");
        var exe = await WriteFake(dir);
        var lead = Build.ClaudeLead(new LeadOptions { Executable = exe, Effort = "low", TimeoutSeconds = 30 });
        await lead.PlanAsync(Request(dir.Path), CancellationToken.None);

        Assert.Contains("--effort low", File.ReadAllText(Path.Combine(dir.Path, "args.txt")));
    }

    private static LeadRequest Request(string repo) =>
        new(repo, "Add a Slug.Truncate method", ["dsh", "codex"], "dotnet build", null);

    private static async Task<string> WriteFake(TempDir dir)
    {
        var body = "{\"type\":\"result\",\"is_error\":false,\"duration_ms\":1,\"total_cost_usd\":0.1," +
            "\"usage\":{\"input_tokens\":1,\"output_tokens\":1},\"modelUsage\":{\"claude-test\":{}},\"structured_output\":" + PlanJson + "}";
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), body);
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
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\ncat \"$d/out.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }
}
