using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// Drives <see cref="CodexAppServerClient"/> against a fake `codex app-server` (a node script) that replays the
/// captured session in Fixtures/cli/codex-appserver.jsonl.
/// </summary>
public class CodexAppServerClientTests
{
    private const string FinalText = "Created `b.txt` with the contents of `a.txt` in uppercase.";

    // One turn of the fixture: 18669 + 18833 input (8192 + 18432 cached), 137 + 20 output.
    private static readonly TokenUsage FixtureTokens = new(37502, 26624, 0, 157, 0);

    private const string FakeScript = """
        import readline from 'node:readline';
        import fs from 'node:fs';
        import path from 'node:path';
        import { fileURLToPath } from 'node:url';
        const dir = path.dirname(fileURLToPath(import.meta.url));
        const lines = fs.readFileSync(path.join(dir, 'fixture.jsonl'), 'utf8').split('\n').filter(l => l.trim());
        fs.appendFileSync(path.join(dir, 'starts.txt'), process.pid + '\n');
        const flag = (name) => fs.existsSync(path.join(dir, name));
        const log = (name, text) => fs.appendFileSync(path.join(dir, name), text + '\n');
        const out = (text) => process.stdout.write(text + '\n');
        const withId = (i, id) => JSON.stringify({ ...JSON.parse(lines[i]), id });
        const replay = () => { for (let i = 4; i <= 52; i++) out(lines[i]); };
        let afterApproval = null;
        const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
        rl.on('line', (line) => {
          if (!line.trim()) return;
          const msg = JSON.parse(line);
          if (msg.method === undefined && msg.id === 'srv-1') {
            log('approval.txt', JSON.stringify(msg.result));
            if (afterApproval) { const run = afterApproval; afterApproval = null; run(); }
            return;
          }
          switch (msg.method) {
            case 'initialize': out(withId(0, msg.id)); break;
            case 'thread/start':
              log('threads.txt', JSON.stringify(msg.params));
              out(withId(1, msg.id));
              out(lines[2]);
              break;
            case 'turn/start':
              log('turns.txt', JSON.stringify(msg.params));
              if (flag('hang-once.flag') && !flag('hung.txt')) {
                log('hung.txt', '1');
                out(JSON.stringify({ id: msg.id, result: { turn: { id: 'hung-turn' } } }));
                break;
              }
              out(withId(3, msg.id));
              if (flag('account.flag')) out(JSON.stringify({ method: 'account/rateLimits/updated', params: { rateLimits: { primary: { usedPercent: 100, resetsAt: 1900000000 } } } }));
              if (flag('hang.flag')) break;
              if (flag('approval.flag')) {
                out(JSON.stringify({ id: 'srv-1', method: 'item/commandExecution/requestApproval', params: { threadId: msg.params.threadId, command: 'x' } }));
                afterApproval = replay;
              } else replay();
              break;
            case 'turn/interrupt':
              log('interrupts.txt', JSON.stringify(msg.params));
              out(JSON.stringify({ id: msg.id, result: {} }));
              if (msg.params.turnId === 'hung-turn')
                out(JSON.stringify({ method: 'turn/completed', params: { threadId: msg.params.threadId, turn: { id: 'hung-turn', status: 'interrupted' } } }));
              break;
            case 'account/rateLimits/read': out(withId(69, msg.id)); break;
          }
        });
        """;

    // The fake starts through cmd and node; with the whole suite running in parallel that can pass the 30 s default.
    private static readonly TimeSpan Handshake = TimeSpan.FromMinutes(2);

    private static async Task<string> WriteFakeAsync(TempDir dir)
    {
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "codex-appserver.jsonl"),
            Path.Combine(dir.Path, "fixture.jsonl"));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "appserver.mjs"), FakeScript);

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

        return exe;
    }

    private static string[] Lines(TempDir dir, string name)
    {
        var path = Path.Combine(dir.Path, name);
        return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).ToArray() : [];
    }

    private static Task<CodexTurnResult> RunAsync(
        CodexAppServerClient client, string cwd, bool readOnly = false, WorkerSettings? settings = null,
        List<string>? lines = null, TimeSpan? limit = null) =>
        client.RunTurnAsync(
            cwd, "Read a.txt, then create b.txt", readOnly, settings,
            l => { lines?.Add(l); return ValueTask.CompletedTask; },
            limit ?? TimeSpan.FromSeconds(60), CancellationToken.None);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Two_runs_in_a_row_share_one_process_and_match_the_fixture()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);
        var seen = new List<string>();

        var first = await RunAsync(client, dir.Path, lines: seen);
        var second = await RunAsync(client, dir.Path);

        Assert.True(first.Completed);
        Assert.Equal(FinalText, first.FinalMessage);
        Assert.Equal(FixtureTokens, first.Tokens);
        Assert.True(second.Completed);
        Assert.Equal(FinalText, second.FinalMessage);
        Assert.Equal(FixtureTokens, second.Tokens);
        Assert.Single(Lines(dir, "starts.txt"));
        Assert.Equal(2, Lines(dir, "threads.txt").Length);
        Assert.Contains(seen, l => l.Contains("\"method\":\"item/started\"") && l.Contains("commandExecution"));
        Assert.Contains(seen, l => l.Contains("\"method\":\"turn/completed\""));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Each_run_starts_an_ephemeral_thread_with_the_sandbox_model_and_effort()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);

        await RunAsync(client, dir.Path, readOnly: true, settings: new WorkerSettings("some-model", "high"));

        var thread = Assert.Single(Lines(dir, "threads.txt"));
        Assert.Contains("\"ephemeral\":true", thread);
        Assert.Contains("\"sandbox\":\"read-only\"", thread);
        Assert.Contains("\"approvalPolicy\":\"never\"", thread);
        Assert.Contains("\"model\":\"some-model\"", thread);
        var turn = Assert.Single(Lines(dir, "turns.txt"));
        Assert.Contains("\"effort\":\"high\"", turn);
        Assert.Contains("\"text\":\"Read a.txt, then create b.txt\"", turn);
    }

    [Theory]
    [InlineData(false, "accept")]
    [InlineData(true, "decline")]
    [Trait("Category", "Slow")]
    public async Task Approval_requests_are_accepted_when_writing_and_declined_when_read_only(bool readOnly, string decision)
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "approval.flag"), "");
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);

        var result = await RunAsync(client, dir.Path, readOnly);

        Assert.True(result.Completed, result.Error);
        Assert.Equal($"{{\"decision\":\"{decision}\"}}", Assert.Single(Lines(dir, "approval.txt")));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_run_over_the_limit_times_out_and_interrupts_the_turn()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "hang.flag"), "");
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);

        var result = await RunAsync(client, dir.Path, limit: TimeSpan.FromMilliseconds(1500));

        Assert.True(result.TimedOut);
        Assert.False(result.Completed);
        Assert.Contains("\"turnId\":\"01a2585c-6a62-7713-8186-25cc629b30bf\"", Assert.Single(Lines(dir, "interrupts.txt")));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_correction_interrupts_the_turn_and_starts_another_on_the_same_thread()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "hang-once.flag"), "");
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);
        var steering = new WorkerSteering();

        var run = RunAsync(client, dir.Path, settings: new WorkerSettings(Steering: steering));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (steering.AcceptedMethod is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.Equal(SteerMethods.TurnInterrupt, steering.Post("use upper case only"));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Completed, result.Error);
        Assert.Equal(FinalText, result.FinalMessage);
        Assert.Contains("\"turnId\":\"hung-turn\"", Assert.Single(Lines(dir, "interrupts.txt")));
        var turns = Lines(dir, "turns.txt");
        Assert.Equal(2, turns.Length);
        Assert.Contains("Correction from the user", turns[1]);
        Assert.Contains("use upper case only", turns[1]);
        // The correction continues the same thread: no second thread/start.
        Assert.Single(Lines(dir, "threads.txt"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_process_quits_when_idle_and_the_next_run_starts_a_new_one()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMilliseconds(200), handshakeTimeout: Handshake);

        await RunAsync(client, dir.Path);
        await Task.Delay(1500);
        var again = await RunAsync(client, dir.Path);

        Assert.True(again.Completed);
        Assert.Equal(2, Lines(dir, "starts.txt").Length);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task CodexWorker_through_the_app_server_reports_the_fixture_result()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        var workDir = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName;
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);
        var worker = Build.CodexWorker(
            new CodexWorkerOptions { Executable = "does-not-exist", UseAppServer = true, Price = new CapatazOptions().CodexPrice },
            appServer: client);
        var lines = new List<OutputLine>();

        var first = await worker.RunAsync(workDir, "Fix the slug", TimeSpan.FromSeconds(30),
            l => { lines.Add(l); return ValueTask.CompletedTask; }, CancellationToken.None);
        var second = await worker.RunAsync(workDir, "Fix it again", TimeSpan.FromSeconds(30),
            _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(FinalText, first.FinalMessage);
        Assert.Equal(FixtureTokens, first.Tokens);
        Assert.NotNull(first.EstimatedCostUsd);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains(lines, l => l.Stream == OutputStream.StdOut && l.Text.Contains("turn/completed"));
        Assert.Single(Lines(dir, "starts.txt"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_forgotten_session_starts_a_new_thread()
    {
        using var dir = new TempDir("capataz-appsrv");
        var exe = await WriteFakeAsync(dir);
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), handshakeTimeout: Handshake);
        var job = new WorkerSettings(Session: "job-1");

        await RunAsync(client, dir.Path, settings: job);
        client.ForgetSession("job-1");
        await RunAsync(client, dir.Path, settings: job);

        Assert.Equal(2, Lines(dir, "threads.txt").Length);
    }
}
