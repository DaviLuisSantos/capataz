using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class AcpWorkerTests
{
    [Fact]
    public void DecidePermission_allows_inside_worktree_and_denies_traversal_or_unsafe_commands()
    {
        using var dir = new TempDir("capataz-acp-perm");
        var insideJson = JsonDocument.Parse($$"""
            {
              "options": [
                { "optionId": "allow-it", "kind": "allow_once" },
                { "optionId": "reject-it", "kind": "reject_once" }
              ],
              "toolCall": {
                "locations": [{ "path": "src/App.cs" }],
                "rawInput": { "command": "dotnet test" }
              }
            }
            """).RootElement;
        var (allowInside, optInside) = AcpWorker.DecidePermission(insideJson, dir.Path);
        Assert.True(allowInside);
        Assert.Equal("allow-it", optInside);

        var outsideJson = JsonDocument.Parse("""
            {
              "options": [
                { "optionId": "allow-it", "kind": "allow_once" },
                { "optionId": "reject-it", "kind": "reject_once" }
              ],
              "toolCall": {
                "locations": [{ "path": "../../secret.txt" }]
              }
            }
            """).RootElement;
        var (allowOutside, optOutside) = AcpWorker.DecidePermission(outsideJson, dir.Path);
        Assert.False(allowOutside);
        Assert.Equal("reject-it", optOutside);

        var unsafeCmd = JsonDocument.Parse("""
            {
              "toolCall": { "rawInput": { "command": "rm -rf /" } }
            }
            """).RootElement;
        var (allowUnsafe, _) = AcpWorker.DecidePermission(unsafeCmd, dir.Path);
        Assert.False(allowUnsafe);
    }

    [Fact]
    public async Task Speaks_acp_jsonrpc_handshake_streams_tool_calls_and_handles_permission()
    {
        using var dir = new TempDir("capataz-acp-stdio");
        var scriptPath = Path.Combine(dir.Path, "acp.mjs");
        await File.WriteAllTextAsync(scriptPath, """
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            let pendingPromptId = null;
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
              } else if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'sess-1' } }));
              } else if (msg.method === 'session/prompt') {
                pendingPromptId = msg.id;
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { update: { sessionUpdate: 'tool_call', title: 'WriteFile', locations: [{ path: 'hello.txt' }] } }
                }));
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: 99,
                  method: 'session/request_permission',
                  params: {
                    options: [{ optionId: 'yes', kind: 'allow_once' }, { optionId: 'no', kind: 'reject_once' }],
                    toolCall: { locations: [{ path: 'hello.txt' }] }
                  }
                }));
              } else if (msg.id === 99 && msg.result?.outcome?.optionId === 'yes') {
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'ACP done.' } } }
                }));
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: pendingPromptId,
                  result: { stopReason: 'end_turn', usage: { inputTokens: 12, outputTokens: 5 } }
                }));
                process.exit(0);
              }
            });
            """);

        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-acp.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0acp.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-acp.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/acp.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var worker = new AcpWorker("custom-acp", new AcpWorkerOptions { Executable = exe });
        var seenActivities = new List<WorkerActivity>();
        var parser = new WorkerActivityParser();

        var result = await worker.RunAsync(dir.Path, "Say hello", TimeSpan.FromSeconds(15), line =>
        {
            if (line.Stream == OutputStream.StdOut && parser.Feed(line.Text) is { } act)
                seenActivities.Add(act);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ACP done.", result.FinalMessage);
        Assert.Equal(12, result.Tokens?.InputTokens);
        Assert.Equal(5, result.Tokens?.OutputTokens);
        Assert.Single(seenActivities);
        Assert.Equal("WriteFile", seenActivities[0].Tool);
        Assert.Equal("hello.txt", seenActivities[0].Target);
    }

    private static Task<WorkerResult> RunAgentAsync(string exe, string dir, string prompt, AcpWorkerOptions? options = null, WorkerSettings? settings = null)
    {
        var worker = new AcpWorker("fake", options ?? new AcpWorkerOptions { Executable = exe });
        return worker.RunAsync(dir, prompt, TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask, CancellationToken.None, settings);
    }

    [Fact]
    public async Task Fs_handlers_read_and_write_inside_the_worktree_and_reject_paths_outside_it()
    {
        using var dir = new TempDir("capataz-acp-fs");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        var work = Path.Combine(RealPath.Resolve(dir.Path), "work");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "hello.txt"), "a\nb\nc");
        var escape = Path.Combine(dir.Path, "escape.txt");

        var prompt = FakeAcpAgent.Command(
        [
            FakeAcpAgent.Step("fs/read_text_file", new { path = Path.Combine(work, "hello.txt") }),
            FakeAcpAgent.Step("fs/read_text_file", new { path = "hello.txt", line = 2, limit = 1 }),
            FakeAcpAgent.Step("fs/write_text_file", new { path = "out/new.txt", content = "written" }),
            FakeAcpAgent.Step("fs/read_text_file", new { path = "../escape.txt" }),
            FakeAcpAgent.Step("fs/write_text_file", new { path = escape, content = "nope" }),
            FakeAcpAgent.Step("fs/read_text_file", new { path = "missing.txt" }),
        ]);
        var result = await RunAgentAsync(exe, work, prompt);

        var results = FakeAcpAgent.Report(result).GetProperty("results");
        Assert.Equal("a\nb\nc", results[0].GetProperty("content").GetString());
        Assert.Equal("b", results[1].GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Object, results[2].ValueKind);
        Assert.Equal("written", await File.ReadAllTextAsync(Path.Combine(work, "out", "new.txt")));
        Assert.Contains("outside the worktree", results[3].GetProperty("error").GetString());
        Assert.Contains("outside the worktree", results[4].GetProperty("error").GetString());
        Assert.False(File.Exists(escape));
        Assert.Equal(-32002, results[5].GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Fs_write_is_denied_in_a_read_only_task_but_reading_still_works()
    {
        using var dir = new TempDir("capataz-acp-fs");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        var work = Path.Combine(RealPath.Resolve(dir.Path), "work");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "hello.txt"), "hi");

        var prompt = FakeAcpAgent.Command(
        [
            FakeAcpAgent.Step("fs/read_text_file", new { path = "hello.txt" }),
            FakeAcpAgent.Step("fs/write_text_file", new { path = "hello.txt", content = "changed" }),
        ]) + "\n" + WorkerPrompts.ReadOnly;
        var result = await RunAgentAsync(exe, work, prompt);

        var results = FakeAcpAgent.Report(result).GetProperty("results");
        Assert.Equal("hi", results[0].GetProperty("content").GetString());
        Assert.Contains("read-only", results[1].GetProperty("error").GetString());
        Assert.Equal("hi", await File.ReadAllTextAsync(Path.Combine(work, "hello.txt")));
    }

    [Fact]
    public async Task Sends_the_run_model_or_the_configured_one_to_the_agent()
    {
        using var dir = new TempDir("capataz-acp-model");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);

        var viaOptions = await RunAgentAsync(exe, dir.Path, FakeAcpAgent.Command(),
            new AcpWorkerOptions { Executable = exe, Model = "cfg-model" });
        var viaSettings = await RunAgentAsync(exe, dir.Path, FakeAcpAgent.Command(),
            new AcpWorkerOptions { Executable = exe, Model = "cfg-model" }, new WorkerSettings(Model: "run-model"));
        var none = await RunAgentAsync(exe, dir.Path, FakeAcpAgent.Command());

        Assert.Equal("cfg-model", FakeAcpAgent.Report(viaOptions).GetProperty("model").GetString());
        Assert.Equal("run-model", FakeAcpAgent.Report(viaSettings).GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, FakeAcpAgent.Report(none).GetProperty("model").ValueKind);
        Assert.Equal(7, viaOptions.Tokens?.CachedInputTokens);
        Assert.Equal(10, viaOptions.Tokens?.InputTokens);
    }

    [Fact]
    public void ResolvePathInside_accepts_paths_in_the_worktree_and_rejects_traversal()
    {
        using var dir = new TempDir("capataz-acp-resolve");
        var work = RealPath.Resolve(dir.Path);

        Assert.Equal(Path.Combine(work, "src", "a.cs"), AcpWorker.ResolvePathInside("src/a.cs", work));
        Assert.Equal(Path.Combine(work, "b.txt"), AcpWorker.ResolvePathInside(Path.Combine(work, "b.txt"), work));
        Assert.Null(AcpWorker.ResolvePathInside("../b.txt", work));
        Assert.Null(AcpWorker.ResolvePathInside("src/../../b.txt", work));
        Assert.Null(AcpWorker.ResolvePathInside(Path.Combine(Path.GetDirectoryName(work)!, "other.txt"), work));
        Assert.Null(AcpWorker.ResolvePathInside("", work));
    }
}
