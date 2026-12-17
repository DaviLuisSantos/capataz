using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CodexParserTests
{
    public static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "codex-sample.jsonl");

    /// <summary>Real output captured in M0, when present on this machine.</summary>
    public static string RealSamplePath => Path.Combine(Path.GetTempPath(), "capataz-m0", "wt-codex.jsonl");

    private static CodexRunAccumulator Parse(IEnumerable<string> lines)
    {
        var acc = new CodexRunAccumulator();
        foreach (var line in lines)
            acc.Add(line);
        return acc;
    }

    [Fact]
    public void Fixture_yields_usage_and_last_agent_message()
    {
        var acc = Parse(File.ReadLines(FixturePath));
        Assert.True(acc.TurnCompleted);
        Assert.Equal("00000000-0000-0000-0000-000000000001", acc.ThreadId);
        Assert.Equal(new TokenUsage(1200, 800, 0, 150, 20), acc.Usage);
        Assert.Equal(1350, acc.Usage!.TotalTokens);
        Assert.Equal("Implemented Slug.From; all 4 tests pass.", acc.FinalMessage);
        Assert.Null(acc.Error);
        Assert.Equal(9, acc.EventCount);
    }

    [Fact]
    public void Real_m0_sample_parses_when_available()
    {
        if (!File.Exists(RealSamplePath))
            return; // Not on this machine; the fixture test covers the format.

        var lines = File.ReadAllLines(RealSamplePath);
        var acc = Parse(lines);
        Assert.True(acc.TurnCompleted);
        Assert.NotNull(acc.Usage);
        Assert.True(acc.Usage!.InputTokens > 0);
        Assert.True(acc.Usage.OutputTokens > 0);
        Assert.True(acc.Usage.CachedInputTokens <= acc.Usage.InputTokens);
        Assert.False(string.IsNullOrWhiteSpace(acc.FinalMessage));
        Assert.Equal(lines.Count(l => l.Trim().Length > 0), acc.EventCount);
    }

    [Fact]
    public void Garbage_and_blank_lines_are_ignored()
    {
        var acc = Parse(["", "not json", "[1,2]", "{\"no_type\":true}", "{\"type\":\"turn.started\"}"]);
        Assert.Equal(1, acc.EventCount);
        Assert.False(acc.TurnCompleted);
        Assert.Null(acc.Usage);
    }

    [Fact]
    public void Several_turns_sum_usage()
    {
        const string turn = "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":10,\"cached_input_tokens\":1,\"output_tokens\":2}}";
        var acc = Parse([turn, turn]);
        Assert.Equal(new TokenUsage(20, 2, 0, 4, 0), acc.Usage);
    }

    [Fact]
    public void Turn_failed_is_captured()
    {
        var acc = Parse(["{\"type\":\"turn.failed\",\"error\":{\"message\":\"usage limit reached\"}}"]);
        Assert.Equal("usage limit reached", acc.Error);
        Assert.False(acc.TurnCompleted);
    }

    private static async Task<string> WriteFakeCodex(TempDir dir)
    {
        File.Copy(FixturePath, Path.Combine(dir.Path, "sample.jsonl"));
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-codex.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho %*> \"%~dp0args.txt\"\r\nmore > \"%~dp0stdin.txt\"\r\ntype \"%~dp0sample.jsonl\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-codex.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\ncat \"$d/sample.jsonl\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return exe;
    }

    private static async Task<WorkerResult> RunFakeCodex(ModelPrice? price)
    {
        using var dir = new TempDir("capataz-codex");
        var exe = await WriteFakeCodex(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = Build.CodexWorker(new CodexWorkerOptions { Executable = exe, Price = price });
        return await worker.RunAsync(workDir, "Fix the slug", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);
    }

    [Fact]
    public async Task CodexWorker_estimates_the_cost_from_the_price()
    {
        var result = await RunFakeCodex(new CapatazOptions().CodexPrice);

        // 800 cached * 0.10 + 400 uncached * 2 + 150 output * 10, per million.
        Assert.Equal(0.00238m, result.EstimatedCostUsd);
    }

    [Fact]
    public async Task CodexWorker_without_price_has_no_cost()
    {
        var result = await RunFakeCodex(null);

        Assert.NotNull(result.Tokens);
        Assert.Null(result.EstimatedCostUsd);
    }

    [Fact]
    public async Task CodexWorker_runs_the_cli_with_expected_flags_and_parses_its_output()
    {
        using var dir = new TempDir("capataz-codex");
        var exe = await WriteFakeCodex(dir);

        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var lines = new List<OutputLine>();
        var worker = Build.CodexWorker(new CodexWorkerOptions { Executable = exe });
        var result = await worker.RunAsync(workDir, "Fix the slug", TimeSpan.FromSeconds(30),
            l => { lines.Add(l); return ValueTask.CompletedTask; }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal(new TokenUsage(1200, 800, 0, 150, 20), result.Tokens);
        Assert.Equal("Implemented Slug.From; all 4 tests pass.", result.FinalMessage);
        Assert.Equal(9, lines.Count(l => l.Stream == OutputStream.StdOut && l.Text.StartsWith('{')));
        Assert.Equal($"exec --json --ephemeral --sandbox workspace-write -C {RealPath.Resolve(workDir)} -", File.ReadAllText(Path.Combine(dir.Path, "args.txt")).Trim());
        Assert.Contains("Fix the slug", File.ReadAllText(Path.Combine(dir.Path, "stdin.txt")));
    }
}
