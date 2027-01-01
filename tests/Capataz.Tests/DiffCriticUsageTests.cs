using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>
/// Tests whose fake CLI must answer within a product time limit run alone. Among the parallel tests, node on the Windows
/// CI runner took up to 25 s to reach the first line of its script (under 0.1 s on the idle machine), too close to the
/// 30 s handshake of <see cref="CodexAppServerClient"/> and to the 30 s <see cref="OpenCodeWorker"/> gives a model to
/// send its first output.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FakeCliTimeLimitCollection
{
    public const string Name = "FakeCliTimeLimit";
}

/// <summary>Usage and cost of the reviewer, for codex (exec and app-server) and claude, against fake CLIs.</summary>
[Collection(FakeCliTimeLimitCollection.Name)]
public class DiffCriticUsageTests
{
    private const string ReviewJson = "{\"approved\":true,\"summary\":\"ok\",\"findings\":[]}";

    private const string Diff = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-x\n+y\n";

    private static async Task<string> WriteFakeAsync(TempDir dir, string output)
    {
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.txt"), output);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-cli.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\nmore > nul\r\nset > \"%~dp0env.txt\"\r\ntype \"%~dp0out.txt\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-cli.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\ncat > /dev/null\nenv > \"$d/env.txt\"\ncat \"$d/out.txt\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static DiffCritic Critic(
        string provider, string exe, CodexAppServerClient? appServer = null, ILogger<DiffCritic>? logger = null)
    {
        var o = new CapatazOptions();
        o.Critic.Provider = provider;
        o.Critic.FallbackProvider = "";
        o.Critic.Executable = exe;
        o.Critic.TimeoutSeconds = 30;
        return Build.DiffCritic(Options.Create(o), logger: logger, appServer: appServer);
    }

    private static CriticRequest Request(string repo) => new(repo, "change x to y", Diff, "dsh");

    [Fact]
    public async Task Codex_exec_review_carries_tokens_and_cost()
    {
        using var dir = new TempDir("capataz-critic-codex");
        var lines = string.Join("\n",
            "{\"type\":\"thread.started\",\"thread_id\":\"t1\"}",
            "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":" + System.Text.Json.JsonSerializer.Serialize(ReviewJson) + "}}",
            "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":1000,\"cached_input_tokens\":400,\"output_tokens\":50}}");
        var exe = await WriteFakeAsync(dir, lines);

        var review = await Critic("codex", exe).ReviewAsync(Request(dir.Path), CancellationToken.None);

        Assert.NotNull(review);
        Assert.True(review.Approved);
        Assert.Equal("codex", review.Provider);
        Assert.NotNull(review.Tokens);
        Assert.Equal(1000, review.Tokens.InputTokens);
        Assert.Equal(400, review.Tokens.CachedInputTokens);
        Assert.Equal(50, review.Tokens.OutputTokens);
        Assert.True(review.CostUsd > 0);
    }

    [Fact]
    public async Task Claude_review_carries_tokens_and_cost_from_the_envelope_and_uses_the_stable_prefix()
    {
        using var dir = new TempDir("capataz-critic-claude");
        var envelope = "{\"type\":\"result\",\"is_error\":false,\"total_cost_usd\":0.25," +
            "\"usage\":{\"input_tokens\":10,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":1000,\"output_tokens\":50}," +
            "\"structured_output\":" + ReviewJson + "}";
        var exe = await WriteFakeAsync(dir, envelope);

        var review = await Critic("claude", exe).ReviewAsync(Request(dir.Path), CancellationToken.None);

        Assert.NotNull(review);
        Assert.Equal("claude", review.Provider);
        Assert.Equal(0.25m, review.CostUsd);
        Assert.NotNull(review.Tokens);
        Assert.Equal(1110, review.Tokens.InputTokens);
        Assert.Equal(1000, review.Tokens.CachedInputTokens);
        Assert.Equal(50, review.Tokens.OutputTokens);
        var env = await File.ReadAllTextAsync(Path.Combine(dir.Path, "env.txt"));
        Assert.Contains("CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS", env, StringComparison.OrdinalIgnoreCase);
    }

    private const string AppServerScript = """
        import readline from 'node:readline';
        import fs from 'node:fs';
        import path from 'node:path';
        import { fileURLToPath } from 'node:url';
        const dir = path.dirname(fileURLToPath(import.meta.url));
        const trace = (text) => fs.appendFileSync(path.join(dir, 'trace.txt'), text + '\n');
        trace('node started');
        const lines = fs.readFileSync(path.join(dir, 'fixture.jsonl'), 'utf8').split('\n').filter(l => l.trim());
        const out = (text) => process.stdout.write(text + '\n');
        const withId = (i, id) => JSON.stringify({ ...JSON.parse(lines[i]), id });
        const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
        rl.on('line', (line) => {
          if (!line.trim()) return;
          const msg = JSON.parse(line);
          trace('received ' + msg.method);
          switch (msg.method) {
            case 'initialize': out(withId(0, msg.id)); break;
            case 'thread/start':
              fs.appendFileSync(path.join(dir, 'threads.txt'), JSON.stringify(msg.params) + '\n');
              out(withId(1, msg.id)); out(lines[2]); break;
            case 'turn/start':
              out(withId(3, msg.id));
              for (let i = 4; i <= 52; i++) out(lines[i]);
              trace('turn answered');
              break;
          }
        });
        rl.on('close', () => trace('stdin closed'));
        """;

    [Fact]
    public async Task Codex_review_runs_through_the_app_server_read_only_when_a_client_is_given()
    {
        using var dir = new TempDir("capataz-critic-appsrv");
        var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "codex-appserver.jsonl"));
        const string finalText = "Created `b.txt` with the contents of `a.txt` in uppercase.";
        var escaped = ReviewJson.Replace("\"", "\\\"");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "fixture.jsonl"), fixture.Replace(finalText, escaped));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "appserver.mjs"), AppServerScript);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-codex.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\necho cmd started>> \"%~dp0trace.txt\"\r\nnode \"%~dp0appserver.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-codex.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/appserver.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var log = new RecordingLogger();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(5), log);
        // The critic executable does not exist: only the app-server can have answered.
        var review = await Critic("codex", "does-not-exist-codex", client, log)
            .ReviewAsync(Request(dir.Path), CancellationToken.None);

        // The message says how far the fake got (cmd, node, each request) and what the critic and the client logged.
        if (review is null)
        {
            var tracePath = Path.Combine(dir.Path, "trace.txt");
            var trace = File.Exists(tracePath) ? await File.ReadAllTextAsync(tracePath) : "(no trace file: the .cmd never ran)";
            Assert.Fail($"No review after {clock.Elapsed.TotalSeconds:F1} s.\nFake trace:\n{trace}\nLog:\n{log.Text}");
        }

        Assert.True(review.Approved);
        Assert.Equal("codex", review.Provider);
        Assert.NotNull(review.Tokens);
        Assert.Equal(37502, review.Tokens.InputTokens);
        var threads = await File.ReadAllTextAsync(Path.Combine(dir.Path, "threads.txt"));
        Assert.Contains("read-only", threads);
    }

    private sealed class RecordingLogger : ILogger<DiffCritic>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public string Text => _lines.IsEmpty ? "(nothing logged)" : string.Join("\n", _lines);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : " | " + exception.Message)}");
    }
}
