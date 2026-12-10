using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CodexLeadTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    private const string Events =
        "{\"type\":\"thread.started\",\"thread_id\":\"t1\"}\n" +
        "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":100,\"cached_input_tokens\":40,\"output_tokens\":20,\"reasoning_output_tokens\":5}}\n";

    /// <summary>Fake codex: records args/stdin and, when plan.json exists, copies it to the path after -o.</summary>
    private static async Task<string> WriteFake(TempDir dir, bool withPlan)
    {
        if (withPlan)
            await File.WriteAllTextAsync(Path.Combine(dir.Path, "plan.json"), PlanJson);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "events.jsonl"), Events);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-codex.cmd");
            await File.WriteAllTextAsync(exe,
                // %~dp0 follows %0, which `shift` moves: keep the script's folder in a variable first.
                "@echo off\r\nset \"D=%~dp0\"\r\necho %*> \"%D%args.txt\"\r\nmore > \"%D%stdin.txt\"\r\n" +
                ":loop\r\nif \"%~1\"==\"\" goto done\r\n" +
                "if \"%~1\"==\"-o\" if exist \"%D%plan.json\" copy /y \"%D%plan.json\" \"%~2\" >nul\r\n" +
                "shift\r\ngoto loop\r\n:done\r\ntype \"%D%events.jsonl\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-codex.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\n" +
                "while [ $# -gt 0 ]; do\n  if [ \"$1\" = \"-o\" ] && [ -f \"$d/plan.json\" ]; then cp \"$d/plan.json\" \"$2\"; fi\n  shift\ndone\ncat \"$d/events.jsonl\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static LeadRequest Request(string repo) =>
        new(repo, "Add a Slug.Truncate method", ["dsh", "codex"], "dotnet build", null);

    [Fact]
    public async Task Runs_read_only_with_output_schema_and_reads_the_plan_from_the_output_file()
    {
        using var dir = new TempDir("capataz-codexlead");
        var exe = await WriteFake(dir, withPlan: true);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var lead = new CodexLead(new CodexLeadOptions { Executable = exe, Model = "m-test", TimeoutSeconds = 30 });
        var result = await lead.PlanAsync(Request(repo), CancellationToken.None);

        Assert.Equal("codex", lead.Name);
        Assert.Null(result.Error);
        Assert.Equal("T1", Assert.Single(result.Plan!.Subtasks).Id);

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("exec", args);
        Assert.Contains("--json", args);
        Assert.Contains("-s read-only", args);
        Assert.Contains("--skip-git-repo-check", args);
        Assert.Contains("--ephemeral", args);
        Assert.Contains("--output-schema", args);
        Assert.Contains("-o ", args);
        Assert.Contains("-m m-test", args);

        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("Slug.Truncate", stdin);
    }

    [Fact]
    public async Task Reports_codex_usage_with_zero_cost()
    {
        using var dir = new TempDir("capataz-codexlead");
        var exe = await WriteFake(dir, withPlan: true);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var result = await new CodexLead(new CodexLeadOptions { Executable = exe, TimeoutSeconds = 30 })
            .PlanAsync(Request(repo), CancellationToken.None);

        Assert.Equal("codex", result.Usage.Provider);
        Assert.Equal(0m, result.Usage.CostUsd);
        Assert.Equal(100, result.Usage.Tokens!.InputTokens);
        Assert.Equal(20, result.Usage.Tokens.OutputTokens);
    }

    [Fact]
    public async Task With_a_price_the_tokens_are_priced_as_an_estimate()
    {
        using var dir = new TempDir("capataz-codexlead");
        var exe = await WriteFake(dir, withPlan: true);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var price = new Capataz.Core.ModelPrice
        {
            CachedInputPerMillion = 0.10m, InputPerMillion = 2m, OutputPerMillion = 10m, PeakMultiplier = 1m, PeakWindowsUtc = [],
        };

        var result = await new CodexLead(new CodexLeadOptions { Executable = exe, TimeoutSeconds = 30, Price = price })
            .PlanAsync(Request(repo), CancellationToken.None);

        // 40 cached x 0.10 + 60 uncached x 2 + 20 output x 10, per million.
        Assert.Equal(0.000324m, result.Usage.CostUsd);
    }

    [Fact]
    public async Task Missing_output_file_becomes_an_error_result()
    {
        using var dir = new TempDir("capataz-codexlead");
        var exe = await WriteFake(dir, withPlan: false);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        var result = await new CodexLead(new CodexLeadOptions { Executable = exe, TimeoutSeconds = 30 })
            .PlanAsync(Request(repo), CancellationToken.None);

        Assert.Null(result.Plan);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Equal("codex", result.Usage.Provider);
    }

    [Fact]
    public async Task Unknown_executable_is_an_error_result()
    {
        var lead = new CodexLead(new CodexLeadOptions { Executable = "definitely-not-codex-xyz" });
        var result = await lead.PlanAsync(Request(Path.GetTempPath()), CancellationToken.None);

        Assert.Null(result.Plan);
        Assert.Contains("not found", result.Error);
    }
}
