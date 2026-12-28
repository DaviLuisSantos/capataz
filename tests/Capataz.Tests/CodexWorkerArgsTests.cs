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
    public async Task A_chat_only_reads_and_runs_outside_a_repository()
    {
        using var dir = new TempDir("capataz-codex-chat");
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-codex.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\necho %*> \"%~dp0args.txt\"\r\nmore >nul\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-codex.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\necho \"$@\" > \"$(dirname \"$0\")/args.txt\"\ncat >/dev/null\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await Build.CodexWorker(new CodexWorkerOptions { Executable = exe }).RunAsync(dir.Path, "Hello", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None, new WorkerSettings(ChatMode: true));

        var args = File.ReadAllText(Path.Combine(dir.Path, "args.txt"));
        Assert.Contains("--sandbox read-only", args);
        Assert.Contains("--skip-git-repo-check", args);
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
    [Trait("Category", "Slow")]
    public async Task The_second_round_continues_the_thread_of_the_first()
    {
        using var dir = new TempDir("capataz-codex-resume");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "appserver.mjs"), """
            import readline from 'node:readline';
            import fs from 'node:fs';
            import path from 'node:path';
            import { fileURLToPath } from 'node:url';
            const dir = path.dirname(fileURLToPath(import.meta.url));
            const out = (o) => process.stdout.write(JSON.stringify(o) + '\n');
            let threads = 0;
            readline.createInterface({ input: process.stdin }).on('line', (line) => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') out({ id: msg.id, result: {} });
              else if (msg.method === 'thread/start') {
                fs.appendFileSync(path.join(dir, 'threads.txt'), 'x\n');
                out({ id: msg.id, result: { thread: { id: 'thread-' + (++threads) } } });
              } else if (msg.method === 'turn/start') {
                const threadId = msg.params.threadId;
                out({ id: msg.id, result: { turn: { id: 'turn' } } });
                out({ method: 'turn/completed', params: { threadId, turn: { id: 'turn', status: 'completed' } } });
              } else if (msg.id !== undefined) out({ id: msg.id, result: {} });
            });
            """);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-codex.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0appserver.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-codex.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/appserver.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: TimeSpan.FromMinutes(2));
        var worker = Build.CodexWorker(new CodexWorkerOptions { UseAppServer = true }, appServer: client);
        var kept = new WorkerSettings(Session: "job-1", KeepSession: true);
        Task<WorkerResult> Run(string prompt, WorkerSettings settings) => worker.RunAsync(
            dir.Path, prompt, TimeSpan.FromSeconds(60), _ => ValueTask.CompletedTask, CancellationToken.None, settings);

        Assert.True(worker.CanResume(kept));
        var first = await Run("Fix it", kept);
        var second = await Run("The build failed", kept with { ResumeSession = first.SessionId });

        Assert.Equal("thread-1", first.SessionId);
        Assert.Equal("thread-1", second.SessionId);
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(dir.Path, "threads.txt")));

        client.ForgetSession("job-1");
        var lost = await Run("The build failed", kept with { ResumeSession = first.SessionId });
        Assert.True(lost.SessionUnusable);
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
