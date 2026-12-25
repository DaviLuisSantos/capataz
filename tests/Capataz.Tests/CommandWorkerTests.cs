using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CommandWorkerTests
{
    private static ValueTask Ignore(OutputLine line) => ValueTask.CompletedTask;

    /// <summary>A worker that runs a local script (cmd on Windows, sh elsewhere) placed in <paramref name="dir"/>.</summary>
    private static CommandWorker Script(TempDir dir, string windows, string unix, bool promptOnStdin = true, params string[] args) =>
        new("local", ScriptOptions(dir, windows, unix, promptOnStdin, args));

    private static CommandWorkerOptions ScriptOptions(TempDir dir, string windows, string unix, bool promptOnStdin, string[] args)
    {
        var isWindows = OperatingSystem.IsWindows();
        var file = Path.Combine(dir.Path, isWindows ? "worker.cmd" : "worker.sh");
        File.WriteAllText(file, isWindows ? "@echo off\r\n" + windows.Replace("\n", "\r\n") + "\r\n" : unix + "\n");
        string[] prefix = isWindows ? ["/d", "/c", @".\worker.cmd"] : ["worker.sh"];
        return new CommandWorkerOptions
        {
            Executable = isWindows ? "cmd" : "sh",
            Args = [.. prefix, .. args],
            PromptOnStdin = promptOnStdin,
        };
    }

    [Fact]
    public void Replaces_every_placeholder()
    {
        var args = CommandWorker.BuildArguments(
            ["--dir={dir}", "{model}", "--effort={effort}", "{prompt}", "plain"],
            "work", "do {model}", new WorkerSettings("m1", "high"));

        Assert.Equal(["--dir=work", "m1", "--effort=high", "do {model}", "plain"], args);
    }

    [Fact]
    public void Omits_arguments_with_an_empty_placeholder()
    {
        var args = CommandWorker.BuildArguments(
            ["run", "--model={model}", "{effort}", "{dir}"], "work", "p", new WorkerSettings(Effort: ""));

        Assert.Equal(["run", "work"], args);
    }

    [Fact]
    public async Task Writes_a_file_and_answers_with_the_prompt_from_stdin()
    {
        using var dir = new TempDir();
        var worker = Script(dir,
            "echo changed> out.txt\necho args %*\nfindstr \"^\"",
            "echo changed > out.txt\necho \"args $*\"\ncat",
            args: ["{model}", "{effort}"]);

        var result = await worker.RunAsync(dir.Path, "fix it", TimeSpan.FromSeconds(30), Ignore,
            CancellationToken.None, new WorkerSettings("m1"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(dir.Path, "out.txt")).Trim());
        Assert.NotNull(result.FinalMessage);
        Assert.Contains("args m1", result.FinalMessage);
        Assert.Contains("fix it", result.FinalMessage);
        Assert.Contains(WorkerPrompts.EditOnly, result.FinalMessage);
        Assert.Null(result.Tokens);
        Assert.Null(result.EstimatedCostUsd);
    }

    [Fact]
    public async Task Provider_keys_are_not_inherited_unless_kept()
    {
        // Unique names: the registry and the environment are process-wide.
        const string foreign = "CAPATAZ_TEST_COMMAND_FOREIGN_KEY", kept = "CAPATAZ_TEST_COMMAND_KEPT_KEY";
        WorkerEnvironment.Register([foreign, kept]);
        Environment.SetEnvironmentVariable(foreign, "foreign-value");
        Environment.SetEnvironmentVariable(kept, "kept-value");
        try
        {
            using var dir = new TempDir();
            var options = ScriptOptions(dir,
                $"echo foreign=[%{foreign}%]\necho kept=[%{kept}%]\necho worker=[%{WorkerEnvironment.WorkerFlag}%]",
                $"echo \"foreign=[${foreign}]\"\necho \"kept=[${kept}]\"\necho \"worker=[${WorkerEnvironment.WorkerFlag}]\"",
                promptOnStdin: false, args: []);
            options.KeepVariables = [kept];

            var result = await new CommandWorker("local", options)
                .RunAsync(dir.Path, "p", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None);

            Assert.Contains("foreign=[]", result.FinalMessage);
            Assert.Contains("kept=[kept-value]", result.FinalMessage);
            Assert.Contains("worker=[1]", result.FinalMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable(foreign, null);
            Environment.SetEnvironmentVariable(kept, null);
        }
    }

    [Theory]
    [InlineData(null, "configured")]
    [InlineData("requested", "requested")]
    public async Task Instructions_go_first_and_the_configured_model_fills_a_missing_one(string? requested, string expected)
    {
        using var dir = new TempDir();
        var options = ScriptOptions(dir,
            "echo args %*\nfindstr \"^\"",
            "echo \"args $*\"\ncat",
            promptOnStdin: true, args: ["{model}"]);
        options.Instructions = "use only these commands";
        options.Model = "configured";
        var worker = new CommandWorker("local", options);

        var result = await worker.RunAsync(dir.Path, "fix it", TimeSpan.FromSeconds(30), Ignore,
            CancellationToken.None, requested is null ? null : new WorkerSettings(requested));

        var message = result.FinalMessage!;
        Assert.Contains("args " + expected, message);
        Assert.True(message.IndexOf("use only these commands", StringComparison.Ordinal)
            < message.IndexOf("fix it", StringComparison.Ordinal), message);
        Assert.Contains(WorkerPrompts.EditOnly, message);
    }

    [Theory]
    [InlineData(true, 1100, 1000, 70)]
    [InlineData(false, 330, 300, 30)]
    public async Task Reads_antigravity_usage_from_the_result_or_else_from_the_steps(
        bool finished, long input, long cached, long output)
    {
        using var dir = new TempDir();
        List<string> lines =
        [
            """{"event":"step_update","step_update":{"usage":{"input_tokens":10,"output_tokens":10,"cache_read_tokens":100}}}""",
            """{"event":"step_update","step_update":{"usage":{"input_tokens":20,"output_tokens":20,"cache_read_tokens":200}}}""",
            """{"event":"step_update","step_update":{"state":"DONE"}}""",
            """{"usage": broken""",
        ];
        if (finished)
            lines.Add("""{"event":"result","result":{"usage":{"input_tokens":100,"output_tokens":70,"cache_read_tokens":1000}}}""");
        File.WriteAllLines(Path.Combine(dir.Path, "out.jsonl"), lines);
        var worker = Script(dir, "type out.jsonl", "cat out.jsonl", promptOnStdin: false);

        var result = await worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None);

        Assert.Equal(new TokenUsage(input, cached, 0, output, 0), result.Tokens);
    }

    [Theory]
    [InlineData("echo ok", @"permission check failed for (?<reason>.*)", null)]
    [InlineData("echo permission check failed for cmd X", @"permission check failed for (?<reason>.*)", "cmd X")]
    [InlineData("echo no match", "", null)]
    [Trait("Category", "Slow")]
    public async Task Output_matching_FailOnOutput_fails_the_run_with_the_reason(string command, string pattern, string? expected)
    {
        using var dir = new TempDir();
        var options = ScriptOptions(dir, command, command, promptOnStdin: false, args: []);
        options.FailOnOutput = pattern;
        var worker = new CommandWorker("local", options);

        var result = await worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.FailureReason);
    }

    [Fact]
    public async Task An_invalid_FailOnOutput_is_reported_when_the_worker_runs()
    {
        using var dir = new TempDir();
        var options = ScriptOptions(dir, "echo x", "echo x", promptOnStdin: false, args: []);
        options.FailOnOutput = "(";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CommandWorker("local", options).RunAsync(dir.Path, "p", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None));
    }

    [Fact]
    public async Task A_silent_run_keeps_the_tail_of_stderr()
    {
        using var dir = new TempDir();
        var worker = Script(dir,
            "for /l %%i in (1,1,8) do echo error %%i 1>&2",
            "i=1; while [ $i -le 8 ]; do echo \"error $i\" >&2; i=$((i+1)); done",
            promptOnStdin: false);

        var result = await worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(30), Ignore, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.FinalMessage);
        Assert.Equal("error 4 error 5 error 6 error 7 error 8", result.ErrorTail);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Timeout_is_reported()
    {
        using var dir = new TempDir();
        var worker = Script(dir, "ping -n 60 127.0.0.1", "sleep 60; echo done");

        var result = await worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(1), Ignore, CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.True(result.Duration < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Missing_executable_throws()
    {
        using var dir = new TempDir();
        var worker = new CommandWorker("ghost", new CommandWorkerOptions { Executable = "capataz-no-such-cli" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.RunAsync(dir.Path, "p", TimeSpan.FromSeconds(5), Ignore, CancellationToken.None));
    }
}
