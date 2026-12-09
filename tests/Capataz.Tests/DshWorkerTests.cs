using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class DshWorkerTests
{
    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "dsh-sample.jsonl");
    private static readonly DateTimeOffset OffPeak = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Synthetic_fixture_is_accumulated()
    {
        var acc = new DshRunAccumulator(new ModelPrice());
        foreach (var line in File.ReadLines(FixturePath))
            acc.Add(line, OffPeak);

        Assert.Equal("session-test-1", acc.SessionId);
        Assert.Equal(2, acc.Steps);
        Assert.Equal(new TokenUsage(3150, 3000, 5, 30, 0), acc.Usage);
        Assert.Equal("Done: Slug.From implemented.", acc.FinalMessage);
        Assert.True(acc.FinalSeen);
        Assert.True(acc.Completed);
        Assert.Equal("end_turn", acc.FinalReason);
        var expected = (3000 * 0.003m + 150 * 0.15m + 30 * 0.60m) / 1_000_000m;
        Assert.Equal(expected, acc.EstimatedCostUsd);
    }

    [Fact]
    public void Final_with_object_reason_is_completed()
    {
        var acc = new DshRunAccumulator();
        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dsh-sample-final-object.jsonl")))
            acc.Add(line, OffPeak);

        Assert.True(acc.FinalSeen);
        Assert.True(acc.Completed);
        Assert.Equal("completed", acc.FinalReason);
        Assert.Equal("All done.", acc.FinalMessage);
    }

    [Fact]
    public void Final_with_non_completed_object_reason_is_not_completed()
    {
        var acc = new DshRunAccumulator();
        acc.Add("{\"type\":\"final\",\"reason\":{\"kind\":\"max_steps\"}}", OffPeak);

        Assert.True(acc.FinalSeen);
        Assert.False(acc.Completed);
        Assert.Equal("max_steps", acc.FinalReason);
    }

    [Fact]
    public void Final_text_is_preferred_over_the_last_text_event()
    {
        var acc = new DshRunAccumulator();
        acc.Add("{\"type\":\"text\",\"text\":\"Looking.\"}", OffPeak);
        acc.Add("{\"type\":\"final\",\"status\":\"completed\",\"text\":\"The whole answer.\"}", OffPeak);

        Assert.Equal("The whole answer.", acc.FinalMessage);
    }

    [Fact]
    public void Real_m0_sample_matches_the_recorded_totals()
    {
        var path = Path.Combine(Path.GetTempPath(), "capataz-m0", "wt-dsh.jsonl");
        if (!File.Exists(path))
            return;
        var acc = new DshRunAccumulator();
        foreach (var line in File.ReadLines(path))
            acc.Add(line, OffPeak);

        Assert.Equal(37, acc.Steps);
        Assert.Equal(804_736, acc.Usage!.CachedInputTokens);
        Assert.Equal(39_927, acc.Usage.InputTokens - acc.Usage.CachedInputTokens);
        Assert.Equal(15_420, acc.Usage.OutputTokens);
    }

    private static async Task<string> WriteFakeAsync(TempDir dir, int extraSteps = 0, bool fail = false, string? text = null)
    {
        File.Copy(FixturePath, Path.Combine(dir.Path, "sample.jsonl"));
        // Emitted before the extra steps, as the model's last words before the limit.
        var textLine = text is null ? null : $"{{\"type\":\"text\",\"text\":\"{text}\"}}";
        var stepLine = "{\"type\":\"status\",\"phase\":\"step_end\",\"turn\":1,\"step\":1,\"usage\":{\"inputTokens\":1,\"outputTokens\":1,\"cacheReadTokens\":0,\"cacheWriteTokens\":0}}";
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-dsh.cmd");
            var body = "@echo off\r\necho %*> \"%~dp0args.txt\"\r\nmore > \"%~dp0stdin.txt\"\r\n";
            if (fail)
                body += "echo dsh: AUTH_FAILED: bad key 1>&2\r\nexit /b 3\r\n";
            else if (extraSteps > 0)
                body += (textLine is null ? "" : $"echo {textLine}\r\n")
                    + string.Concat(Enumerable.Repeat($"echo {stepLine}\r\n", extraSteps)) + "ping -n 30 127.0.0.1 >nul\r\n";
            else
                body += "type \"%~dp0sample.jsonl\"\r\n";
            await File.WriteAllTextAsync(exe, body);
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-dsh.sh");
            var body = "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" > \"$d/args.txt\"\ncat > \"$d/stdin.txt\"\n";
            if (fail)
                body += "echo 'dsh: AUTH_FAILED: bad key' >&2\nexit 3\n";
            else if (extraSteps > 0)
                body += (textLine is null ? "" : $"echo '{textLine}'\n")
                    + string.Concat(Enumerable.Repeat($"echo '{stepLine}'\n", extraSteps)) + "sleep 30\n";
            else
                body += "cat \"$d/sample.jsonl\"\n";
            await File.WriteAllTextAsync(exe, body);
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    [Fact]
    public async Task Worker_passes_expected_args_and_stdin_and_parses_output()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe }, new FixedTime(OffPeak));

        var result = await worker.RunAsync(workDir, "Fix the slug", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal(new TokenUsage(3150, 3000, 5, 30, 0), result.Tokens);
        Assert.Equal("Done: Slug.From implemented.", result.FinalMessage);
        Assert.NotNull(result.EstimatedCostUsd);
        var real = RealPath.Resolve(workDir);
        Assert.Equal($"--profile headless --json --permission-mode workspace-write --approval-policy never --add-dir {real} -",
            File.ReadAllText(Path.Combine(dir.Path, "args.txt")).Trim());
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains("Fix the slug", stdin);
        Assert.Contains(WorkerPrompts.EditOnly, stdin);
    }

    [Fact]
    public async Task Step_limit_kills_the_process_and_reports_step_limit_not_timeout()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir, extraSteps: 5);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe, MaxSteps = 2 });

        var result = await worker.RunAsync(workDir, "x", TimeSpan.FromSeconds(60),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.True(result.StepLimitHit);
        Assert.False(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.Equal("step limit 2 reached", result.FinalMessage);
        Assert.True(result.Duration < TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task Read_only_prompt_runs_in_read_only_mode_without_a_writable_dir()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe });

        await worker.RunAsync(workDir, "Where is the slug?\n\n" + WorkerPrompts.ReadOnly, TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal("--profile headless --json --permission-mode read-only --approval-policy never -",
            File.ReadAllText(Path.Combine(dir.Path, "args.txt")).Trim());
        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin.txt"));
        Assert.Contains(WorkerPrompts.ReadOnly, stdin);
        Assert.DoesNotContain(WorkerPrompts.EditOnly, stdin);
    }

    [Fact]
    public async Task Step_limit_on_a_read_only_run_keeps_the_last_model_text()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir, extraSteps: 5, text: "Partial answer.");
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe, MaxSteps = 2 });

        var result = await worker.RunAsync(workDir, "x\n\n" + WorkerPrompts.ReadOnly, TimeSpan.FromSeconds(60),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.True(result.StepLimitHit);
        Assert.False(result.Cancelled);
        Assert.Equal("Partial answer.", result.FinalMessage);
    }

    [Fact]
    public async Task Failure_without_final_reports_the_last_dsh_error_line()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir, fail: true);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe });

        var result = await worker.RunAsync(workDir, "x", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(3, result.ExitCode);
        Assert.StartsWith("dsh: AUTH_FAILED:", result.FinalMessage);
    }

    [Fact]
    public async Task Final_with_error_reason_extracts_error_message_and_populates_FinalMessage_and_ErrorTail()
    {
        var acc = new DshRunAccumulator();
        acc.Add("""{"type":"status","phase":"turn_end","turn":1,"reason":{"kind":"error","error":{"message":"Insufficient Balance (request_id: req-1)","code":"QUOTA","status":402}}}""", OffPeak);
        acc.Add("""{"type":"final","sessionId":"s1","reason":{"kind":"error","error":{"message":"Insufficient Balance (request_id: req-1)","code":"QUOTA","status":402}},"text":""}""", OffPeak);

        Assert.True(acc.FinalSeen);
        Assert.False(acc.Completed);
        Assert.Equal("QUOTA (402): Insufficient Balance (request_id: req-1)", acc.Error);

        using var dir = new TempDir("capataz-dsh-quota");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "quota.jsonl"),
            "{\"type\":\"final\",\"reason\":{\"kind\":\"error\",\"error\":{\"message\":\"Insufficient Balance\",\"code\":\"QUOTA\",\"status\":402}},\"text\":\"\"}\n");
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-dsh-quota.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nmore > nul\r\ntype \"%~dp0quota.jsonl\"\r\nexit /b 1\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-dsh-quota.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\ncat >/dev/null\ncat \"$(dirname \"$0\")/quota.jsonl\"\nexit 1\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe });
        var result = await worker.RunAsync(workDir, "x", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("QUOTA (402): Insufficient Balance", result.FinalMessage);
        Assert.Equal("QUOTA (402): Insufficient Balance", result.ErrorTail);
    }

    [Fact]
    public void Quota_error_fixture_yields_a_QUOTA_error()
    {
        var acc = new DshRunAccumulator();
        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "dsh-quota-error.ndjson")))
            acc.Add(line, OffPeak);

        Assert.False(acc.Completed);
        Assert.Contains("QUOTA", acc.Error);
    }

    [Fact]
    public async Task Deepseek_model_adds_patch_arg_and_removes_the_temp_file()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe });

        await worker.RunAsync(workDir, "x", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None, new WorkerSettings(Model: "deepseek-v4-pro"));

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt")).Trim();
        Assert.Contains("--profile headless --patch ", args);
        var patch = args.Split(" ")[3].Trim((char)34);
        Assert.False(File.Exists(patch));
    }

    [Fact]
    public async Task Non_deepseek_or_missing_model_has_no_patch_arg()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = new DshWorker(new DshOptions { Executable = exe });

        await worker.RunAsync(workDir, "x", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None, new WorkerSettings(Model: "claude-sonnet"));

        Assert.DoesNotContain("--patch", File.ReadAllText(Path.Combine(dir.Path, "args.txt")));
    }

    [Fact]
    public async Task Model_price_overrides_the_default_price()
    {
        using var dir = new TempDir("capataz-dsh");
        var exe = await WriteFakeAsync(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var opts = new DshOptions { Executable = exe };
        opts.ModelPrices["deepseek-flash"] = new ModelPrice { InputPerMillion = 0m, CachedInputPerMillion = 0m, OutputPerMillion = 0m };
        var worker = new DshWorker(opts, new FixedTime(OffPeak));

        var result = await worker.RunAsync(workDir, "x", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None, new WorkerSettings(Model: "deepseek-flash"));

        Assert.Equal(0m, result.EstimatedCostUsd);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
