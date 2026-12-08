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
}
