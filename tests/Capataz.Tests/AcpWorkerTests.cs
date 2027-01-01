using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Server;
using Capataz.Tests.Support;

namespace Capataz.Tests;

[Collection(FakeCliTimeLimitCollection.Name)]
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
                const image = msg.params.prompt[1];
                if (image?.type !== 'image' || image.mimeType !== 'image/png' || image.data !== 'AQI=') process.exit(3);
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
        var image = Path.Combine(dir.Path, "sheet.png");
        await File.WriteAllBytesAsync(image, [1, 2]);

        var result = await worker.RunAsync(dir.Path, "Say hello", TimeSpan.FromSeconds(60), line =>
        {
            if (line.Stream == OutputStream.StdOut && parser.Feed(line.Text) is { } act)
                seenActivities.Add(act);
            return ValueTask.CompletedTask;
        }, CancellationToken.None, new WorkerSettings(Images: [new PromptImage(image, "image/png")]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ACP done.", result.FinalMessage);
        Assert.Equal(12, result.Tokens?.InputTokens);
        Assert.Equal(5, result.Tokens?.OutputTokens);
        Assert.Single(seenActivities);
        Assert.Equal("WriteFile", seenActivities[0].Tool);
        Assert.Equal("hello.txt", seenActivities[0].Target);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Slow")]
    public async Task A_refused_read_outside_the_worktree_fails_the_run_only_without_an_answer(bool answers, bool fails)
    {
        using var dir = new TempDir("capataz-acp-denied");
        var outside = Path.Combine(Path.GetTempPath(), "capataz-data", "health.json").Replace("\\", "\\\\");
        var scriptPath = Path.Combine(dir.Path, "acp.mjs");
        await File.WriteAllTextAsync(scriptPath, $$"""
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            const out = (o) => console.log(JSON.stringify(o));
            let promptId = null;
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') out({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } });
              else if (msg.method === 'session/new') out({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'sess-1' } });
              else if (msg.method === 'session/prompt') {
                promptId = msg.id;
                out({ jsonrpc: '2.0', id: 7, method: 'session/request_permission', params: {
                  options: [{ optionId: 'yes', kind: 'allow_once' }, { optionId: 'no', kind: 'reject_once' }],
                  toolCall: { title: 'ReadFile', locations: [{ path: '{{outside}}' }] } } });
              } else if (msg.id === 7) {
                if ({{(answers ? "true" : "false")}})
                  out({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Answered without it.' } } } });
                out({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn' } });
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
        var work = Path.Combine(dir.Path, "work");
        Directory.CreateDirectory(work);
        var lines = new List<OutputLine>();

        var result = await new AcpWorker("fake", new AcpWorkerOptions { Executable = exe }).RunAsync(
            work, "Check the health", TimeSpan.FromSeconds(20),
            line => { lock (lines) lines.Add(line); return ValueTask.CompletedTask; }, CancellationToken.None);

        var logged = Assert.Single(lines, l => l.Text.StartsWith("[capataz] permission refused", StringComparison.Ordinal));
        Assert.Contains("ReadFile", logged.Text);
        Assert.Contains("health.json", logged.Text);
        if (fails)
            Assert.Contains("health.json", result.FailureReason);
        else
        {
            Assert.Null(result.FailureReason);
            Assert.Equal("Answered without it.", result.FinalMessage);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_second_round_prompts_the_session_of_the_first()
    {
        using var dir = new TempDir("capataz-acp-resume");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        await using var pool = Build.AcpProcessPool();
        var worker = new AcpWorker("pooled", new AcpWorkerOptions { Executable = exe, Pooled = true }, pool: pool);
        var kept = new WorkerSettings(KeepSession: true);
        Task<WorkerResult> Run(WorkerSettings settings) => worker.RunAsync(
            dir.Path, FakeAcpAgent.Command(), TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask,
            CancellationToken.None, settings);

        Assert.True(worker.CanResume(kept));
        var first = await Run(kept);
        var second = await Run(kept with { ResumeSession = first.SessionId });
        var unknown = await Run(kept with { ResumeSession = "sess-gone" });

        Assert.Equal("sess-1", first.SessionId);
        Assert.Equal("sess-1", second.SessionId);
        // No second session/new: the agent still reports the session of the first round, from the same process.
        Assert.Equal("sess-1", FakeAcpAgent.Report(second).GetProperty("session").GetString());
        Assert.Equal(1, pool.ProcessesStarted);
        Assert.True(unknown.SessionUnusable);

        // With its session forgotten the process is as good as any other; kept, it is the last choice.
        await using (var other = await pool.AcquireAsync("pooled", new AcpWorkerOptions { Executable = exe }, CancellationToken.None))
        {
            Assert.True(other.Reused);
            Assert.True((await Run(kept)).SessionId is not null); // a second process, which keeps its own session
        }
        worker.ForgetSession("sess-1");
        Assert.True((await Run(kept with { ResumeSession = "sess-1" })).SessionUnusable);
    }

    private static Task<WorkerResult> RunAgentAsync(string exe, string dir, string prompt, AcpWorkerOptions? options = null, WorkerSettings? settings = null)
    {
        var worker = new AcpWorker("fake", options ?? new AcpWorkerOptions { Executable = exe });
        return worker.RunAsync(dir, prompt, TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask, CancellationToken.None, settings);
    }

    [Fact]
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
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

    /// <summary>A data directory with its worktree inside, as the server lays it out.</summary>
    private static (DataPaths Paths, string Work) CreateDataDirectory(string dir)
    {
        var paths = new DataPaths(Path.Combine(dir, "data"));
        var work = paths.TaskWorktree("t1");
        Directory.CreateDirectory(work);
        return (paths, work);
    }

    private static JsonElement PermissionRequest(string? kind, string path, object? rawInput = null) =>
        JsonSerializer.SerializeToElement(new
        {
            options = new[] { new { optionId = "a", kind = "allow_once" }, new { optionId = "r", kind = "reject_once" } },
            toolCall = new { kind, locations = new[] { new { path } }, rawInput },
        });

    [Fact]
    public void DecidePermission_allows_reading_the_logs_database_and_health_outside_the_worktree()
    {
        using var dir = new TempDir("capataz-acp-readable");
        var (paths, work) = CreateDataDirectory(dir.Path);
        var readable = ServiceCollectionExtensions.ReadableOutside(paths);
        var log = paths.WorkerLog("t0");
        File.WriteAllText(log, "line");

        foreach (var path in new[]
        {
            log, paths.LogsDirectory, paths.DatabasePath, paths.DatabasePath + "-wal", paths.DatabasePath + "-shm",
            Path.Combine(paths.Root, "health.json"),
        })
        {
            foreach (var kind in new[] { "read", "search" })
                Assert.Equal((true, "a"), AcpWorker.DecidePermission(PermissionRequest(kind, path), work, readableOutside: readable));
            Assert.Equal((true, "a"), AcpWorker.DecidePermission(PermissionRequest("read", path), work, readOnly: true, readable));
            Assert.Equal((false, "r"), AcpWorker.DecidePermission(PermissionRequest("read", path), work));
        }
    }

    [Fact]
    public void ReadableOutside_includes_existing_toolchain_dirs_and_never_allows_writes()
    {
        using var dir = new TempDir("capataz-acp-toolchain");
        var (paths, work) = CreateDataDirectory(dir.Path);
        var readable = ServiceCollectionExtensions.ReadableOutside(paths);
        var tools = ServiceCollectionExtensions.ToolchainDirectories().ToList();

        // The tests run with the .NET SDK, so at least that one is there.
        Assert.Contains(tools, d => Directory.Exists(Path.Combine(d, "sdk")));
        foreach (var tool in tools)
        {
            Assert.Contains(tool, readable);
            Assert.Equal((true, "a"), AcpWorker.DecidePermission(PermissionRequest("read", tool), work, readableOutside: readable));
            foreach (var kind in new[] { "edit", "delete", "execute" })
                Assert.Equal((false, "r"), AcpWorker.DecidePermission(PermissionRequest(kind, tool), work, readableOutside: readable));
        }
    }

    [Fact]
    public void DecidePermission_still_denies_secrets_traversal_writes_and_commands_outside_the_worktree()
    {
        using var dir = new TempDir("capataz-acp-readable");
        var (paths, work) = CreateDataDirectory(dir.Path);
        var readable = ServiceCollectionExtensions.ReadableOutside(paths);
        var log = paths.WorkerLog("t0");
        var config = Path.Combine(paths.Root, "config.json");
        File.WriteAllText(log, "line");
        File.WriteAllText(config, "{}");

        JsonElement[] denied =
        [
            PermissionRequest("read", config),
            PermissionRequest("search", paths.Root),
            PermissionRequest("read", Path.Combine(paths.Root, "remote-token")),
            PermissionRequest("read", Path.Combine(paths.LogsDirectory, "..", "config.json")),
            PermissionRequest("read", "../../logs/t0.jsonl"),
            PermissionRequest("read", log, new { path = config }),
            PermissionRequest("edit", log),
            PermissionRequest("delete", log),
            PermissionRequest("move", log),
            PermissionRequest(null, log),
            PermissionRequest("execute", log),
            PermissionRequest("read", log, new { command = "cat config.json" }),
        ];

        foreach (var request in denied)
            Assert.Equal((false, "r"), AcpWorker.DecidePermission(request, work, readableOutside: readable));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Fs_read_reaches_the_readable_files_outside_the_worktree_and_write_never_does()
    {
        using var dir = new TempDir("capataz-acp-fs-outside");
        var exe = await FakeAcpAgent.CreateAsync(dir.Path);
        var (paths, work) = CreateDataDirectory(dir.Path);
        var log = paths.WorkerLog("t0");
        var config = Path.Combine(paths.Root, "config.json");
        await File.WriteAllTextAsync(log, "line");
        await File.WriteAllTextAsync(config, "secret");

        var worker = new AcpWorker("fake", new AcpWorkerOptions { Executable = exe },
            readableOutside: ServiceCollectionExtensions.ReadableOutside(paths));
        // The server is still writing its log while the agent reads it.
        await using var writer = new FileStream(log, FileMode.Open, FileAccess.Write, FileShare.Read);
        var result = await worker.RunAsync(work, FakeAcpAgent.Command(
        [
            FakeAcpAgent.Step("fs/read_text_file", new { path = log }),
            FakeAcpAgent.Step("fs/read_text_file", new { path = config }),
            FakeAcpAgent.Step("fs/write_text_file", new { path = log, content = "changed" }),
        ]), TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask, CancellationToken.None);

        var results = FakeAcpAgent.Report(result).GetProperty("results");
        Assert.Equal("line", results[0].GetProperty("content").GetString());
        Assert.Contains("outside the worktree", results[1].GetProperty("error").GetString());
        Assert.Contains("outside the worktree", results[2].GetProperty("error").GetString());
        await writer.DisposeAsync();
        Assert.Equal("line", await File.ReadAllTextAsync(log));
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

    [Fact]
    public void ResolvePathInside_and_IsInsideBoundary_accept_windows_uri_paths()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var dir = new TempDir("capataz-acp-winuri");
        var work = RealPath.Resolve(dir.Path);
        var insideSlash = "/" + Path.Combine(work, "docs", "PLANO.md").Replace('\\', '/');
        var outsideSlash = "/" + Path.Combine(Path.GetDirectoryName(work)!, "secret.txt").Replace('\\', '/');

        Assert.Equal(Path.Combine(work, "docs", "PLANO.md"), AcpWorker.ResolvePathInside(insideSlash, work));
        Assert.Null(AcpWorker.ResolvePathInside(outsideSlash, work));

        var permInside = JsonDocument.Parse($$"""
            { "toolCall": { "locations": [{ "path": {{JsonSerializer.Serialize(insideSlash)}} }] } }
            """).RootElement;
        var permOutside = JsonDocument.Parse($$"""
            { "toolCall": { "locations": [{ "path": {{JsonSerializer.Serialize(outsideSlash)}} }] } }
            """).RootElement;
        Assert.True(AcpWorker.IsInsideBoundary(permInside, work));
        Assert.False(AcpWorker.IsInsideBoundary(permOutside, work));
    }

    [Fact]
    public void WithQuotaFailure_marks_quota_notice_as_failed_and_keeps_code_answers()
    {
        var quota = new WorkerResult(
            0, null,
            "⚠ Third-party quota reached. Please switch to Gemini models or upgrade your subscription to increase your limits. Resets in 114h59m23s.",
            false, false, TimeSpan.FromSeconds(1));
        var converted = AcpWorker.WithQuotaFailure(quota);
        Assert.Equal(1, converted.ExitCode);
        Assert.Contains("quota reached", converted.FailureReason);
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(converted.FailureReason).Class);

        var normalAnswer = new WorkerResult(
            0, null,
            "The quota reached error is handled in FailureClass.cs:\n```csharp\n// quota reached\n```",
            false, false, TimeSpan.FromSeconds(1));
        var kept = AcpWorker.WithQuotaFailure(normalAnswer);
        Assert.Equal(0, kept.ExitCode);
        Assert.Null(kept.FailureReason);
    }

    [Fact]
    public async Task A_turn_that_ends_with_thinking_alone_goes_on_in_the_same_session()
    {
        using var dir = new TempDir("capataz-acp-thinking");
        var script = Path.Combine(dir.Path, "acp-thinking.mjs");
        await File.WriteAllTextAsync(script, """
            import readline from 'node:readline';
            const say = (o) => console.log(JSON.stringify({ jsonrpc: '2.0', ...o }));
            let prompts = 0;
            readline.createInterface({ input: process.stdin }).on('line', (line) => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') say({ id: msg.id, result: { protocolVersion: 1 } });
              else if (msg.method === 'session/new') say({ id: msg.id, result: { sessionId: 'sess-1' } });
              else if (msg.method === 'session/prompt' && ++prompts === 1)
                say({ id: msg.id, result: { stopReason: 'end_turn', usage: { outputTokens: 0, thoughtTokens: 32000 } } });
              else if (msg.method === 'session/prompt') {
                say({ method: 'session/update', params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'the plan' } } } });
                say({ id: msg.id, result: { stopReason: 'end_turn', usage: { outputTokens: 7, thoughtTokens: 1 } } });
              }
            });
            """);

        var worker = new AcpWorker("custom-acp", new AcpWorkerOptions { Executable = "node", Arguments = [script] });
        var result = await worker.RunAsync(dir.Path, "Plan it", TimeSpan.FromSeconds(60), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.Equal("the plan", result.FinalMessage);
        Assert.Equal(32001, result.Tokens?.ReasoningOutputTokens);
    }

    [Fact]
    public async Task A_long_prompt_reaches_an_agent_that_is_still_talking()
    {
        using var dir = new TempDir("capataz-acp-talking");
        var script = Path.Combine(dir.Path, "acp-talking.mjs");
        // The write blocks until someone reads it, and the prompt is only read after it: both are larger than a pipe holds.
        await File.WriteAllTextAsync(script, """
            import fs from 'node:fs';
            import readline from 'node:readline';
            const say = (o) => fs.writeSync(1, JSON.stringify({ jsonrpc: '2.0', ...o }) + '\n');
            readline.createInterface({ input: process.stdin }).on('line', (line) => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') say({ id: msg.id, result: { protocolVersion: 1 } });
              else if (msg.method === 'session/new') {
                say({ id: msg.id, result: { sessionId: 'sess-1' } });
                say({ method: 'session/update', params: { update: { sessionUpdate: 'available_commands_update', filler: 'x'.repeat(500000) } } });
              } else if (msg.method === 'session/prompt') {
                const length = String(msg.params.prompt[0].text.length);
                say({ method: 'session/update', params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: length } } } });
                say({ id: msg.id, result: { stopReason: 'end_turn' } });
              }
            });
            """);

        var worker = new AcpWorker("custom-acp", new AcpWorkerOptions { Executable = "node", Arguments = [script] });
        var result = await worker.RunAsync(dir.Path, new string('p', 500_000), TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(40));

        Assert.False(result.TimedOut);
        Assert.True(int.Parse(result.FinalMessage!) >= 500_000);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_agent_that_goes_silent_gets_one_more_try_on_a_new_process()
    {
        using var dir = new TempDir("capataz-acp-silent");
        var script = Path.Combine(dir.Path, "acp-silent.mjs");
        await File.WriteAllTextAsync(script, """
            import fs from 'node:fs';
            import readline from 'node:readline';
            const say = (o) => console.log(JSON.stringify({ jsonrpc: '2.0', ...o }));
            readline.createInterface({ input: process.stdin }).on('line', (line) => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') say({ id: msg.id, result: { protocolVersion: 1 } });
              else if (msg.method === 'session/new') say({ id: msg.id, result: { sessionId: 'sess-1' } });
              else if (msg.method === 'session/prompt') {
                if (!fs.existsSync('tried')) return fs.writeFileSync('tried', '');
                say({ method: 'session/update', params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'here' } } } });
                say({ id: msg.id, result: { stopReason: 'end_turn' } });
              }
            });
            """);

        // Also the time the agent has to start, so it is not shorter.
        var worker = new AcpWorker("custom-acp", new AcpWorkerOptions { Executable = "node", Arguments = [script], SilenceTimeoutSeconds = 5 });
        var result = await worker.RunAsync(dir.Path, "Plan it", TimeSpan.FromSeconds(60), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(dir.Path, "tried")));
        Assert.Equal("here", result.FinalMessage);
        Assert.Null(result.FailureReason);
    }

    [Fact]
    public async Task Tool_call_update_notifications_do_not_emit_duplicate_tool_calls()
    {
        using var dir = new TempDir("capataz-acp-update");
        var scriptPath = Path.Combine(dir.Path, "acp-updates.mjs");
        await File.WriteAllTextAsync(scriptPath, """
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
              } else if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'sess-1' } }));
              } else if (msg.method === 'session/prompt') {
                console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'tool_call', title: 'git status' } } }));
                console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'tool_call_update', title: 'git status' } } }));
                console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'tool_call_update', title: 'git status' } } }));
                console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'ok' } } } }));
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
                process.exit(0);
              }
            });
            """);

        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "acp-updates.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0acp-updates.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "acp-updates.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/acp-updates.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var worker = new AcpWorker("custom-acp", new AcpWorkerOptions { Executable = exe });
        var parser = new WorkerActivityParser();
        var activities = new List<WorkerActivity>();

        var result = await worker.RunAsync(dir.Path, "Run once", TimeSpan.FromSeconds(15), line =>
        {
            if (line.Stream == OutputStream.StdOut && parser.Feed(line.Text) is { } act)
                activities.Add(act);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Single(activities);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Tool_calls_carry_their_id_and_end_once_with_the_final_status()
    {
        using var dir = new TempDir("capataz-acp-ids");
        var scriptPath = Path.Combine(dir.Path, "acp-ids.mjs");
        await File.WriteAllTextAsync(scriptPath, """
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            const up = (update) => console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update } }));
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
              } else if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'sess-1' } }));
              } else if (msg.method === 'session/prompt') {
                up({ sessionUpdate: 'tool_call', toolCallId: 'c1', title: 'git status', kind: 'execute', status: 'pending' });
                up({ sessionUpdate: 'tool_call_update', toolCallId: 'c1', status: 'in_progress' });
                up({ sessionUpdate: 'tool_call_update', toolCallId: 'c1', status: 'completed', rawOutput: { exit_code: 0 } });
                up({ sessionUpdate: 'tool_call_update', toolCallId: 'c1', status: 'completed' });
                up({ sessionUpdate: 'tool_call', toolCallId: 'c2', title: 'Read x', kind: 'read', status: 'pending' });
                up({ sessionUpdate: 'tool_call_update', toolCallId: 'c2', status: 'failed', content: [{ type: 'content', content: { type: 'text', text: 'no such file\nsecond line' } }] });
                up({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'ok' } });
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
                process.exit(0);
              }
            });
            """);

        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "acp-ids.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0acp-ids.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "acp-ids.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/acp-ids.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var worker = new AcpWorker("custom-acp", new AcpWorkerOptions { Executable = exe });
        var lines = new List<string>();
        var parser = new WorkerActivityParser();
        var activities = new List<WorkerActivity>();

        var result = await worker.RunAsync(dir.Path, "Run", TimeSpan.FromSeconds(15), line =>
        {
            if (line.Stream == OutputStream.StdOut)
            {
                lines.Add(line.Text);
                if (parser.Feed(line.Text) is { } act) activities.Add(act);
            }
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var docs = lines.Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var starts = docs.Where(d => d.GetProperty("type").GetString() == "tool_call").ToList();
        var ends = docs.Where(d => d.GetProperty("type").GetString() == "tool_call_update").ToList();
        Assert.Equal(["c1", "c2"], starts.Select(d => d.GetProperty("callId").GetString()!).ToArray());
        Assert.Equal(2, ends.Count);
        Assert.Equal("c1", ends[0].GetProperty("callId").GetString());
        Assert.Equal("completed", ends[0].GetProperty("status").GetString());
        Assert.Equal(0, ends[0].GetProperty("exitCode").GetInt32());
        Assert.Equal("c2", ends[1].GetProperty("callId").GetString());
        Assert.Equal("failed", ends[1].GetProperty("status").GetString());
        Assert.Equal("no such file", ends[1].GetProperty("error").GetString());
        Assert.Equal(2, activities.Count); // the end lines are not activities: the stuck detector is unaffected
    }
}

/// <summary>Interrupting an ACP run: <c>session/cancel</c> within <see cref="ProcessRunner.InterruptGrace"/>, else a kill.</summary>
[Collection(InterruptGraceCollection.Name)]
public class AcpCancelTests : IDisposable
{
    private readonly TimeSpan _previousGrace = ProcessRunner.InterruptGrace;

    // The grace is a static that the server sets from its options: pin the default for these tests.
    public AcpCancelTests() => ProcessRunner.InterruptGrace = TimeSpan.FromSeconds(5);

    public void Dispose() => ProcessRunner.InterruptGrace = _previousGrace;

    /// <summary>
    /// Agent that never answers a prompt starting with "hang" (it only streams "working"), and on session/cancel
    /// appends the session to a marker file and answers the pending prompt with stopReason "cancelled".
    /// </summary>
    private static async Task<(string Exe, string Marker)> CreateAgentAsync(string dir)
    {
        var marker = Path.Combine(dir, "cancelled.txt");
        var script = """
            import readline from 'node:readline';
            import fs from 'node:fs';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            const out = (o) => console.log(JSON.stringify(o));
            const chunk = (text) => out({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: session, update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } });
            let sessions = 0, session = null, promptId = null;
            rl.on('close', () => process.exit(0));
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                out({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } });
              } else if (msg.method === 'session/new') {
                session = 'sess-' + (++sessions);
                out({ jsonrpc: '2.0', id: msg.id, result: { sessionId: session } });
              } else if (msg.method === 'session/prompt') {
                promptId = msg.id;
                if (msg.params.prompt[0].text.startsWith('hang')) { chunk('working'); return; }
                chunk(JSON.stringify({ pid: process.pid, session }));
                out({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn' } });
              } else if (msg.method === 'session/cancel') {
                fs.appendFileSync(MARKER, msg.params.sessionId + '\n');
                out({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'cancelled' } });
              }
            });
            """.Replace("MARKER", JsonSerializer.Serialize(marker));
        await File.WriteAllTextAsync(Path.Combine(dir, "cancel-agent.mjs"), script);

        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir, "cancel-agent.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0cancel-agent.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir, "cancel-agent.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/cancel-agent.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return (exe, marker);
    }

    /// <summary>Runs a prompt that hangs and cancels the run as soon as the agent starts working on it.</summary>
    private static async Task<WorkerResult> RunAndCancelAsync(AcpWorker worker, string dir)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        return await worker.RunAsync(dir, "hang", TimeSpan.FromSeconds(60), line =>
        {
            if (line.Stream == OutputStream.StdOut && line.Text.Contains("\"working\""))
                cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
    }

    private static Task<WorkerResult> RunAsync(AcpWorker worker, string dir, string prompt) =>
        worker.RunAsync(dir, prompt, TimeSpan.FromSeconds(20), _ => ValueTask.CompletedTask, CancellationToken.None);

    [Fact]
    public async Task Cancelled_run_sends_session_cancel_and_keeps_the_pooled_process()
    {
        using var dir = new TempDir("capataz-acp-cancel");
        var (exe, marker) = await CreateAgentAsync(dir.Path);
        await using var pool = Build.AcpProcessPool();
        var worker = new AcpWorker("pooled", new AcpWorkerOptions { Executable = exe, Pooled = true }, pool: pool);

        var cancelled = await RunAndCancelAsync(worker, dir.Path);
        Assert.True(cancelled.Cancelled);
        Assert.False(cancelled.TimedOut);
        Assert.Equal("sess-1", (await File.ReadAllTextAsync(marker)).Trim());

        // The agent answered the cancelled prompt, so its process went back to the pool.
        var next = await RunAsync(worker, dir.Path, "report");
        Assert.Equal(0, next.ExitCode);
        Assert.Equal("sess-2", FakeAcpAgent.Report(next).GetProperty("session").GetString());
        Assert.Equal(1, pool.ProcessesStarted);
    }

    [Fact]
    public async Task A_correction_cancels_the_prompt_and_continues_in_the_same_session()
    {
        using var dir = new TempDir("capataz-acp-cancel");
        var (exe, marker) = await CreateAgentAsync(dir.Path);
        var worker = new AcpWorker("plain", new AcpWorkerOptions { Executable = exe });
        var steering = new WorkerSteering();
        string? method = null;

        var result = await worker.RunAsync(dir.Path, "hang", TimeSpan.FromSeconds(60), line =>
        {
            if (method is null && line.Stream == OutputStream.StdOut && line.Text.Contains("\"working\""))
                method = steering.Post("use the new API");
            return ValueTask.CompletedTask;
        }, CancellationToken.None, new WorkerSettings(Steering: steering));

        Assert.Equal(SteerMethods.SessionCancel, method);
        Assert.False(result.Cancelled);
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("sess-1", (await File.ReadAllTextAsync(marker)).Trim());
        // The correction went as a new prompt of the same session, which the agent answered.
        Assert.Equal("sess-1", FakeAcpAgent.Report(result).GetProperty("session").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Timed_out_run_sends_session_cancel_before_closing_the_agent()
    {
        using var dir = new TempDir("capataz-acp-cancel");
        var (exe, marker) = await CreateAgentAsync(dir.Path);
        var worker = new AcpWorker("plain", new AcpWorkerOptions { Executable = exe });

        var result = await worker.RunAsync(dir.Path, "hang", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask, CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("sess-1", (await File.ReadAllTextAsync(marker)).Trim());
    }

    [Fact]
    public async Task Zero_grace_kills_the_agent_without_session_cancel()
    {
        ProcessRunner.InterruptGrace = TimeSpan.Zero;
        using var dir = new TempDir("capataz-acp-cancel");
        var (exe, marker) = await CreateAgentAsync(dir.Path);
        await using var pool = Build.AcpProcessPool();
        var worker = new AcpWorker("pooled", new AcpWorkerOptions { Executable = exe, Pooled = true }, pool: pool);

        var cancelled = await RunAndCancelAsync(worker, dir.Path);
        Assert.True(cancelled.Cancelled);
        Assert.False(File.Exists(marker));

        // The interrupted process was killed: the next run starts a new one.
        var next = await RunAsync(worker, dir.Path, "report");
        Assert.Equal("sess-1", FakeAcpAgent.Report(next).GetProperty("session").GetString());
        Assert.Equal(2, pool.ProcessesStarted);
    }
}
