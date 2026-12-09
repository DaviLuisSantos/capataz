using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>Scripted ACP agent (node) that reports which process and session served each prompt.</summary>
internal static class FakeAcpAgent
{
    private const string Script = """
        import readline from 'node:readline';
        const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
        const out = (o) => console.log(JSON.stringify(o));
        let inits = 0, sessions = 0, seq = 0;
        let session = null, model = null, promptId = null, cmd = {}, steps = [], results = [];
        function next() {
          if (steps.length === 0) return finish();
          const s = steps.shift();
          out({ jsonrpc: '2.0', id: 'fs-' + (++seq), method: s.method, params: { sessionId: session, ...s.params } });
        }
        function finish() {
          const report = { pid: process.pid, session, model, inits, results };
          out({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: session, update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: JSON.stringify(report) } } } });
          out({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn', usage: { inputTokens: 10, outputTokens: 3, cacheReadTokens: 7 } } });
          if (cmd.exitAfter) setTimeout(() => process.exit(0), 50);
        }
        rl.on('close', () => process.exit(0));
        rl.on('line', (line) => {
          if (!line.trim()) return;
          const msg = JSON.parse(line);
          if (msg.method === 'initialize') {
            inits++;
            out({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } });
          } else if (msg.method === 'session/new') {
            session = 'sess-' + (++sessions);
            model = null;
            out({ jsonrpc: '2.0', id: msg.id, result: { sessionId: session } });
          } else if (msg.method === 'session/set_model') {
            model = msg.params.modelId;
            out({ jsonrpc: '2.0', id: msg.id, result: {} });
          } else if (msg.method === 'session/prompt') {
            promptId = msg.id;
            cmd = JSON.parse(msg.params.prompt[0].text.split('\n')[0]);
            if (cmd.die) process.exit(1);
            steps = cmd.steps || [];
            results = [];
            next();
          } else if (typeof msg.id === 'string' && msg.id.startsWith('fs-')) {
            results.push(msg.error ? { error: msg.error.message, code: msg.error.code } : msg.result);
            next();
          }
        });
        """;

    public static async Task<string> CreateAsync(string dir)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "agent.mjs"), Script);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir, "fake-agent.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0agent.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir, "fake-agent.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/agent.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    /// <summary>First line of the prompt is the command the agent follows; fs steps are agent-to-client requests.</summary>
    public static string Command(object[]? steps = null, bool exitAfter = false, bool die = false) =>
        JsonSerializer.Serialize(new { steps = steps ?? [], exitAfter, die });

    public static object Step(string method, object @params) => new { method, @params };

    public static JsonElement Report(WorkerResult result)
    {
        Assert.NotNull(result.FinalMessage);
        return JsonDocument.Parse(result.FinalMessage!).RootElement.Clone();
    }
}

public class AcpProcessPoolTests
{
    private static Task<WorkerResult> RunAsync(AcpWorker worker, string dir, string prompt) =>
        worker.RunAsync(dir, prompt, TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask, CancellationToken.None);

    [Fact]
    public async Task Pooled_worker_reuses_the_process_and_opens_a_new_session_per_run()
    {
        using var dir = new TempDir("capataz-acp-pool");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        await using var pool = new AcpProcessPool();
        var worker = new AcpWorker("pooled", new AcpWorkerOptions { Executable = exe, Pooled = true }, pool: pool);

        var first = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());
        var second = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        var a = FakeAcpAgent.Report(first);
        var b = FakeAcpAgent.Report(second);
        Assert.Equal(a.GetProperty("pid").GetInt32(), b.GetProperty("pid").GetInt32());
        Assert.Equal("sess-1", a.GetProperty("session").GetString());
        Assert.Equal("sess-2", b.GetProperty("session").GetString());
        Assert.Equal(1, b.GetProperty("inits").GetInt32());
        Assert.Equal(1, pool.ProcessesStarted);
        Assert.Equal(7, second.Tokens?.CachedInputTokens);
    }

    [Fact]
    public async Task Concurrent_runs_of_the_same_worker_get_separate_processes()
    {
        using var dir = new TempDir("capataz-acp-pool");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        await using var pool = new AcpProcessPool();
        var options = new AcpWorkerOptions { Executable = exe, Pooled = true };

        await using var one = await pool.AcquireAsync("w", options, CancellationToken.None);
        await using var two = await pool.AcquireAsync("w", options, CancellationToken.None);
        Assert.NotSame(one, two);

        Assert.Equal(2, pool.ProcessesStarted);
    }

    [Fact]
    public async Task Pooled_worker_restarts_after_the_process_dies_or_a_run_fails()
    {
        using var dir = new TempDir("capataz-acp-pool");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        await using var pool = new AcpProcessPool();
        var worker = new AcpWorker("pooled", new AcpWorkerOptions { Executable = exe, Pooled = true }, pool: pool);

        // The agent answers and exits by itself while parked in the pool.
        var first = await RunAsync(worker, dir.Path, FakeAcpAgent.Command(exitAfter: true));
        await Task.Delay(600);
        var second = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());
        Assert.NotEqual(
            FakeAcpAgent.Report(first).GetProperty("pid").GetInt32(),
            FakeAcpAgent.Report(second).GetProperty("pid").GetInt32());

        // The agent crashes in the middle of a run: that run fails and its process is not parked.
        var crashed = await RunAsync(worker, dir.Path, FakeAcpAgent.Command(die: true));
        Assert.Null(crashed.FinalMessage);
        var third = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());
        Assert.Equal(0, third.ExitCode);
        Assert.Equal("sess-1", FakeAcpAgent.Report(third).GetProperty("session").GetString());
        Assert.Equal(3, pool.ProcessesStarted);
    }

    [Fact]
    public async Task Idle_process_is_closed_after_the_idle_timeout()
    {
        using var dir = new TempDir("capataz-acp-pool");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        await using var pool = new AcpProcessPool();
        var worker = new AcpWorker("pooled", new AcpWorkerOptions { Executable = exe, Pooled = true, IdleSeconds = 1 }, pool: pool);

        var first = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        var second = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());

        Assert.NotEqual(
            FakeAcpAgent.Report(first).GetProperty("pid").GetInt32(),
            FakeAcpAgent.Report(second).GetProperty("pid").GetInt32());
        Assert.Equal(2, pool.ProcessesStarted);
    }

    [Fact]
    public async Task Worker_without_pooling_starts_a_process_per_run()
    {
        using var dir = new TempDir("capataz-acp-pool");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        await using var pool = new AcpProcessPool();
        var worker = new AcpWorker("plain", new AcpWorkerOptions { Executable = exe }, pool: pool);

        var first = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());
        var second = await RunAsync(worker, dir.Path, FakeAcpAgent.Command());

        Assert.Equal(0, first.ExitCode);
        Assert.NotEqual(
            FakeAcpAgent.Report(first).GetProperty("pid").GetInt32(),
            FakeAcpAgent.Report(second).GetProperty("pid").GetInt32());
        Assert.Equal(0, pool.ProcessesStarted);
    }
}
