using Capataz.Core.Orchestration;
using Capataz.Core.Tasks;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class CodexWorkerArgsTests
{
    [Fact]
    public void Change_without_settings_writes_in_the_workspace()
    {
        Assert.Equal(
            ["exec", "--json", "--ephemeral", "--sandbox", "workspace-write", "-C", "/w", "-"],
            CodexWorker.BuildArguments("/w"));
    }

    [Fact]
    public void Read_only_without_settings_uses_the_read_only_sandbox()
    {
        Assert.Equal(
            ["exec", "--json", "--ephemeral", "--sandbox", "read-only", "-C", "/w", "-"],
            CodexWorker.BuildArguments("/w", readOnly: true));
    }

    [Theory]
    [InlineData(false, "workspace-write")]
    [InlineData(true, "read-only")]
    public void Settings_add_model_and_effort_before_the_stdin_marker(bool readOnly, string sandbox)
    {
        Assert.Equal(
            ["exec", "--json", "--ephemeral", "--sandbox", sandbox, "-C", "/w", "-m", "some-model", "-c", "model_reasoning_effort=high", "-"],
            CodexWorker.BuildArguments("/w", new WorkerSettings("some-model", "high"), readOnly));
    }

    [Fact]
    public void Effort_alone_omits_the_model()
    {
        var args = CodexWorker.BuildArguments("/w", new WorkerSettings(Effort: "low"));

        Assert.DoesNotContain("-m", args);
        Assert.Contains("model_reasoning_effort=low", args);
    }

    [Fact]
    public void Exec_runs_without_persisting_the_session()
    {
        Assert.Contains("--ephemeral", CodexWorker.BuildArguments("/w"));
    }

    [Fact]
    public async Task Failed_run_keeps_the_stderr_tail_without_the_stdin_notice()
    {
        using var dir = new TempDir("capataz-codex-err");
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-codex.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\nmore >nul\r\necho Reading additional input from stdin... 1>&2\r\necho boom 1>&2\r\nexit /b 2\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-codex.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\ncat >/dev/null\necho 'Reading additional input from stdin...' >&2\necho boom >&2\nexit 2\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        var worker = Build.CodexWorker(new CodexWorkerOptions { Executable = exe });

        var result = await worker.RunAsync(workDir, "Fix it", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("boom", result.ErrorTail);
    }

    [Fact]
    public void A_session_does_not_change_the_exec_arguments()
    {
        Assert.Equal(
            CodexWorker.BuildArguments("/w", new WorkerSettings("some-model")),
            CodexWorker.BuildArguments("/w", new WorkerSettings("some-model", Session: "job-1")));
    }

    private static TaskState TaskFor(string? jobId, string? model = null) => new()
    {
        Id = "t1", RepoPath = "/r", Prompt = "p", Worker = "codex", BaseRef = "HEAD", BaseCommit = "abc",
        JobId = jobId, Model = model,
    };

    [Fact]
    public void Only_a_codex_worker_on_the_app_server_gets_the_job_as_its_session()
    {
        var exec = Build.CodexWorker(new CodexWorkerOptions());
        var appServer = Build.CodexWorker(new CodexWorkerOptions { UseAppServer = true },
            appServer: new CodexAppServerClient("does-not-exist", TimeSpan.FromMinutes(1)));
        var noReuse = Build.CodexWorker(new CodexWorkerOptions { UseAppServer = true, ReuseThreads = false },
            appServer: new CodexAppServerClient("does-not-exist", TimeSpan.FromMinutes(1)));

        Assert.Null(TaskOrchestrator.SettingsFor(exec, TaskFor("job-1")));
        Assert.Equal(new WorkerSettings("m"), TaskOrchestrator.SettingsFor(exec, TaskFor("job-1", "m")));
        Assert.Equal(new WorkerSettings(Session: "job-1"), TaskOrchestrator.SettingsFor(appServer, TaskFor("job-1")));
        Assert.Null(TaskOrchestrator.SettingsFor(appServer, TaskFor(null)));
        Assert.Null(TaskOrchestrator.SettingsFor(noReuse, TaskFor("job-1")));
    }

    [Fact]
    public void Codex_models_have_verified_defaults_and_are_configurable()
    {
        var options = new Capataz.Core.CapatazOptions();
        Assert.Equal(["gpt-6-luna", "gpt-5.6-terra"], WorkerDefaults.Resolve("codex", options).Models);

        options.Workers["codex"] = new Capataz.Core.WorkerEntryOptions { Models = ["cheap-model", "big-model"] };

        Assert.Equal(["cheap-model", "big-model"], WorkerDefaults.Resolve("codex", options).Models);

        // An empty list leaves the model to Codex's own config.toml, as before.
        options.Workers["codex"] = new Capataz.Core.WorkerEntryOptions { Models = [] };
        Assert.Empty(WorkerDefaults.Resolve("codex", options).Models);
    }

    [Fact]
    public void Codex_app_server_stays_opt_in()
    {
        // Issue #40 benchmark: the app-server was not faster than `codex exec` on small tasks.
        Assert.False(new Capataz.Core.CapatazOptions().CodexUseAppServer);
    }
}
