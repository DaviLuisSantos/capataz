using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ClaudeLeadPrefixTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    private const string Envelope =
        "{\"type\":\"result\",\"is_error\":false,\"duration_ms\":10,\"total_cost_usd\":0.1,\"structured_output\":" + PlanJson + "}";

    private static async Task<string> WriteFake(TempDir dir)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"), Envelope);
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

    private static LeadRequest Request(string repo, Func<string, ValueTask>? onLine = null) =>
        new(repo, "Add a Slug.Truncate method", ["dsh", "codex"], "dotnet build", null, OnLine: onLine);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StablePrefix_controls_flags_and_env(bool stable)
    {
        using var dir = new TempDir("capataz-lead-prefix");
        var exe = await WriteFake(dir);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, StablePrefix = stable, TimeoutSeconds = 30 });

        var result = await lead.PlanAsync(Request(repo), CancellationToken.None);

        Assert.NotNull(result.Plan);
        var args = await File.ReadAllTextAsync(Path.Combine(dir.Path, "args.txt"));
        var env = await File.ReadAllTextAsync(Path.Combine(dir.Path, "env.txt"));
        Assert.Equal(stable, args.Contains("--disable-slash-commands"));
        Assert.Equal(stable, args.Contains("--strict-mcp-config"));
        Assert.Equal(stable, env.Contains("CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS=1"));
        Assert.Equal(stable, env.Contains("CLAUDE_CODE_DISABLE_ATTACHMENTS=1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamPlan_asks_for_partial_messages(bool stream)
    {
        using var dir = new TempDir("capataz-lead-stream");
        var exe = await WriteFake(dir);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, StreamPlan = stream, TimeoutSeconds = 30 });

        var result = await lead.PlanAsync(Request(repo), CancellationToken.None);

        Assert.NotNull(result.Plan);
        var args = await File.ReadAllTextAsync(Path.Combine(dir.Path, "args.txt"));
        Assert.Equal(stream, args.Contains("--include-partial-messages"));
    }

    [Fact]
    public async Task OnLine_receives_stdout_lines()
    {
        using var dir = new TempDir("capataz-lead-online");
        var exe = await WriteFake(dir);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lines = new List<string>();
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, TimeoutSeconds = 30 });

        var result = await lead.PlanAsync(Request(repo, l => { lines.Add(l); return ValueTask.CompletedTask; }), CancellationToken.None);

        Assert.NotNull(result.Plan);
        Assert.Contains(lines, l => l.Contains("\"type\":\"result\""));
    }
}
