using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class OpenCodeWorkerTests
{
    /// <summary>
    /// Fake <c>opencode run --format json</c>: records each model in calls.txt and answers according to its name:
    /// "limited" gets a 429 of that model on stderr, "daily" the account's free-models-per-day 429, "dailylog119" that
    /// limit in the 1.19 log while OpenCode keeps retrying, "quotes" quotes the limit's name in its request and answer
    /// and succeeds, "missing" a ProviderModelNotFoundError, "denied" a 401; any other one succeeds and reports its
    /// arguments, stdin and key in the text part.
    /// </summary>
    private const string Script = """
        import fs from 'node:fs';
        import path from 'node:path';
        import { fileURLToPath } from 'node:url';
        const args = process.argv.slice(2);
        const model = args[args.indexOf('-m') + 1];
        fs.appendFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), 'calls.txt'), model + '\n');
        const out = (type, part) => console.log(JSON.stringify({ type, part }));
        let input = '';
        process.stdin.on('data', (d) => (input += d));
        process.stdin.on('end', () => {
          const log = (service, status) => console.error('ERROR 2026-12-11T15:33:54 +1ms service=' + service +
            ' error={"statusCode":' + status + ',"requestBodyValues":"secret prompt"}');
          // The log format of OpenCode 1.19: no service and no status.
          const limited = () => console.error('timestamp=2026-12-12T11:10:25.149Z level=ERROR run=5f43007a message="stream error"' +
            ' providerID=openrouter modelID=google/gemma:free agent=build error.error="AI_APICallError: [Google AI Studio]' +
            ' google/gemma:free is temporarily rate-limited upstream. Please retry shortly"');
          if (model.includes('stuck119')) {
            for (let i = 0; i < 3; i++) limited();
            setInterval(() => {}, 1000);
            return;
          }
          if (model.includes('recovers119')) limited();
          if (model.includes('silent')) {
            // Accepts the request and never answers, logs or exits.
            setInterval(() => {}, 1000);
            return;
          }
          if (model.includes('failing500')) {
            // OpenCode on a provider that is down: logs each 5xx and keeps retrying.
            for (let i = 0; i < 3; i++) log('llm providerID=openrouter', 503);
            setInterval(() => {}, 1000);
            return;
          }
          if (model.includes('overloaded')) {
            console.error('AI_APICallError: Provider returned error (status 502)');
            process.exitCode = 1;
            return;
          }
          if (model.includes('dailylog119')) {
            console.error('timestamp=2026-12-12T11:10:25.149Z level=ERROR run=5f43007a message="stream error"' +
              ' providerID=openrouter modelID=a/dailylog119:free agent=build error.error="AI_APICallError: Rate limit exceeded:' +
              ' free-models-per-day. Add 10 credits to unlock 1000 free model requests per day"');
            setInterval(() => {}, 1000);
            return;
          }
          if (model.includes('quotes')) {
            console.error('ERROR 2026-12-11T15:33:54 +1ms service=llm providerID=openrouter' +
              ' error={"statusCode":500,"requestBodyValues":"handle free-models-per-day"}');
            out('step_start', {});
            out('text', { text: 'Done: the free-models-per-day limit is now handled.' });
            out('step_finish', { reason: 'stop', cost: 0, tokens: { total: 10, input: 5, output: 5 } });
            return;
          }
          if (model.includes('daily')) {
            console.error('AI_APICallError: Rate limit exceeded: free-models-per-day (status 429)');
            process.exitCode = 1;
            return;
          }
          if (model.includes('retrying')) {
            // OpenCode on a 429: logs it, retries and never exits.
            for (let i = 0; i < 3; i++) log('llm providerID=openrouter', 429);
            setInterval(() => {}, 1000);
          } else if (model.includes('limited')) {
            console.error('AI_APICallError: Rate limit exceeded (status 429)');
            console.error('    at handler (provider.js:10:5)');
            process.exitCode = 1;
          } else if (model.includes('missing')) {
            console.error('ProviderModelNotFoundError: ProviderModelNotFoundError');
            for (let i = 0; i < 8; i++) console.error('    at getModel (provider.js:' + i + ':1)');
            process.exitCode = 1;
          } else if (model.includes('denied')) {
            console.error('AI_APICallError: Unauthorized (status 401)');
            process.exitCode = 1;
          } else {
            log('mcp key=ai-memory', 500);
            console.log('plain progress line');
            out('step_start', {});
            out('text', { text: JSON.stringify({ args, input, key: process.env.OPENROUTER_API_KEY, db: process.env.OPENCODE_DB }) });
            out('step_finish', { reason: 'stop', cost: 0,
              tokens: { total: 1250, input: 400, output: 150, reasoning: 50, cache: { write: 50, read: 600 } } });
          }
        });
        """;

    private static async Task<string> CreateFakeOpenCodeAsync(string dir)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "opencode.mjs"), Script);
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(dir, "fake-opencode.cmd");
            await File.WriteAllTextAsync(cmd, "@echo off\r\nnode \"%~dp0opencode.mjs\" %*\r\n");
            return cmd;
        }

        var sh = Path.Combine(dir, "fake-opencode.sh");
        await File.WriteAllTextAsync(sh, "#!/bin/sh\nexec node \"$(dirname \"$0\")/opencode.mjs\" \"$@\"\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private static OpenCodeWorker Worker(string exe, params string[] models) =>
        new(new OpenCodeOptions { Executable = exe, Models = [.. models] },
            environment: name => name == "OPENROUTER_API_KEY" ? "test-key" : null);

    private static Task<WorkerResult> RunAsync(
        OpenCodeWorker worker, string dir, WorkerSettings? settings = null, List<OutputLine>? lines = null) =>
        worker.RunAsync(dir, "Fix soma & keep \"quotes\"", TimeSpan.FromSeconds(30), line =>
        {
            lines?.Add(line);
            return ValueTask.CompletedTask;
        }, CancellationToken.None, settings);

    private static string[] Calls(string dir) => File.ReadAllLines(Path.Combine(dir, "calls.txt"));

    [Fact]
    public async Task Sends_the_prompt_on_stdin_and_reads_the_answer_and_tokens()
    {
        using var dir = new TempDir("capataz-opencode");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var lines = new List<OutputLine>();

        var result = await RunAsync(Worker(exe, "openrouter/google/gemma:free"), dir.Path, lines: lines);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.FailureReason);
        Assert.Equal(0m, result.EstimatedCostUsd);
        Assert.Equal(new TokenUsage(1050, 600, 50, 200, 50), result.Tokens);
        Assert.Contains(lines, l => l.Text == "plain progress line");

        var answer = JsonDocument.Parse(result.FinalMessage!).RootElement;
        var args = answer.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToList();
        Assert.Equal(new[] { "run", "--format", "json", "-m", "openrouter/google/gemma:free", "--dir" }, args.Take(6).ToArray());
        Assert.Equal("--dangerously-skip-permissions", args[7]);
        Assert.Equal(new[] { "--title", "capataz", "--print-logs", "--log-level", "ERROR" }, args.Skip(8).ToArray());
        Assert.DoesNotContain(lines, l => l.Text.Contains("secret prompt"));
        var input = answer.GetProperty("input").GetString()!;
        Assert.StartsWith("Fix soma & keep \"quotes\"", input);
        Assert.Contains(WorkerPrompts.EditOnly, input);
        Assert.Equal("test-key", answer.GetProperty("key").GetString());
    }

    [Fact]
    public async Task A_rate_limited_or_missing_model_hands_over_to_the_next()
    {
        using var dir = new TempDir("capataz-opencode-failover");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/limited:free", "openrouter/b/missing:free", "openrouter/c/good:free"), dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.FailureReason);
        Assert.Contains("openrouter/c/good:free", result.FinalMessage);
        Assert.Equal(new[] { "openrouter/a/limited:free", "openrouter/b/missing:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    public async Task A_model_that_keeps_retrying_a_rate_limit_is_stopped_and_the_next_one_runs()
    {
        using var dir = new TempDir("capataz-opencode-retrying");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/retrying:free", "openrouter/c/good:free"), dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.Cancelled);
        Assert.False(result.TimedOut);
        Assert.Equal(new[] { "openrouter/a/retrying:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Theory]
    [InlineData("openrouter/a/silent:free")]
    [InlineData("openrouter/a/failing500:free")]
    [InlineData("openrouter/a/overloaded:free")]
    public async Task A_model_that_stops_answering_or_is_down_hands_over_to_the_next(string broken)
    {
        using var dir = new TempDir("capataz-opencode-down");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var worker = new OpenCodeWorker(
            new OpenCodeOptions { Executable = exe, Models = [broken, "openrouter/c/good:free"], IdleTimeoutSeconds = 5 },
            environment: _ => "test-key");

        var result = await RunAsync(worker, dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal(new[] { broken, "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    public async Task When_every_model_is_down_another_worker_may_take_over()
    {
        using var dir = new TempDir("capataz-opencode-all-down");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/overloaded:free"), dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(FailureClass.TransientInfra,
            FailureClassifier.Classify($"{WorkerFailures.Denied}: {result.FailureReason}").Class);
    }

    [Fact]
    public async Task The_next_run_does_not_start_on_the_model_that_was_just_unavailable()
    {
        using var dir = new TempDir("capataz-opencode-cooldown");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var worker = Worker(exe, "openrouter/a/limited:free", "openrouter/c/good:free");

        await RunAsync(worker, dir.Path);
        var second = await RunAsync(worker, dir.Path);

        Assert.Equal(0, second.ExitCode);
        Assert.Equal(new[] { "openrouter/a/limited:free", "openrouter/c/good:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    public async Task A_retry_that_works_in_the_119_log_format_is_a_success()
    {
        using var dir = new TempDir("capataz-opencode-recovers");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var lines = new List<OutputLine>();

        var result = await RunAsync(Worker(exe, "openrouter/a/recovers119:free", "openrouter/c/good:free"), dir.Path, lines: lines);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.FailureReason);
        Assert.Single(Calls(dir.Path));
        Assert.DoesNotContain(lines, l => l.Text.Contains("level=ERROR"));
    }

    [Fact]
    public async Task A_model_stuck_on_a_rate_limit_in_the_119_log_format_hands_over()
    {
        using var dir = new TempDir("capataz-opencode-stuck");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/stuck119:free", "openrouter/c/good:free"), dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/stuck119:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    public async Task The_daily_free_limit_skips_the_other_free_models_and_tries_a_paid_one()
    {
        using var dir = new TempDir("capataz-opencode-daily");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var lines = new List<OutputLine>();

        var result = await RunAsync(Worker(exe,
            "openrouter/a/daily:free", "openrouter/b/good:free", "openrouter/openrouter/free", "openrouter/c/paid-good"),
            dir.Path, lines: lines);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/daily:free", "openrouter/c/paid-good" }, Calls(dir.Path));
        Assert.Contains(lines, l => l.Text.Contains("daily limit of OpenRouter free models") && l.Text.Contains("paid-good"));
    }

    [Fact]
    public async Task The_daily_free_limit_with_only_free_models_is_an_exhausted_quota_after_one_call()
    {
        using var dir = new TempDir("capataz-opencode-daily-only");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/daily:free", "openrouter/b/good:free", "openrouter/openrouter/free"), dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/daily:free" }, Calls(dir.Path));
        Assert.Contains("free-models-per-day", result.FailureReason);
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(result.FailureReason).Class);
    }

    [Fact]
    public async Task The_daily_free_limit_in_the_119_log_stops_the_retrying_run_at_once()
    {
        using var dir = new TempDir("capataz-opencode-daily-log");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await RunAsync(Worker(exe, "openrouter/a/dailylog119:free", "openrouter/b/good:free", "openrouter/c/paid-good"), dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/dailylog119:free", "openrouter/c/paid-good" }, Calls(dir.Path));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(25), $"the retrying run was not stopped ({watch.Elapsed})");
    }

    [Fact]
    public async Task Quoting_the_daily_limit_in_the_request_or_the_answer_is_not_hitting_it()
    {
        using var dir = new TempDir("capataz-opencode-quotes");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/quotes:free", "openrouter/b/good:free"), dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.FailureReason);
        Assert.Equal(new[] { "openrouter/a/quotes:free" }, Calls(dir.Path));
        Assert.Contains("free-models-per-day", result.FinalMessage);
    }

    /// <summary>The user's own OpenCode database may belong to another version, which makes the CLI fail at startup.</summary>
    [Fact]
    public async Task It_runs_on_its_own_database()
    {
        using var dir = new TempDir("capataz-opencode-db");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var db = Path.Combine(dir.Path, "data", "opencode.db");
        var worker = new OpenCodeWorker(new OpenCodeOptions { Executable = exe, Models = ["openrouter/c/good:free"] },
            environment: _ => "test-key", databasePath: db);

        var result = await RunAsync(worker, dir.Path);

        Assert.Equal(db, JsonDocument.Parse(result.FinalMessage!).RootElement.GetProperty("db").GetString());
        Assert.True(Directory.Exists(Path.GetDirectoryName(db)));
    }

    [Fact]
    public async Task Every_model_used_up_is_an_exhausted_quota()
    {
        using var dir = new TempDir("capataz-opencode-quota");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/limited:free", "openrouter/b/missing:free"), dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ProviderModelNotFoundError", result.ErrorTail);
        Assert.Equal(0m, result.EstimatedCostUsd);
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(result.FailureReason).Class);
        Assert.Equal(2, Calls(dir.Path).Length);
    }

    [Fact]
    public async Task The_requested_model_is_tried_before_the_configured_ones()
    {
        using var dir = new TempDir("capataz-opencode-model");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/c/good:free"), dir.Path,
            new WorkerSettings(Model: "openrouter/x/limited:free"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/x/limited:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    public async Task Another_error_fails_without_trying_the_next_model()
    {
        using var dir = new TempDir("capataz-opencode-auth");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/denied:free", "openrouter/c/good:free"), dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(FailureClass.ProviderAuthOrBilling, FailureClassifier.Classify(result.FailureReason).Class);
        Assert.Single(Calls(dir.Path));
    }

    [Fact]
    public async Task Without_the_api_key_it_fails_before_starting_the_cli()
    {
        using var dir = new TempDir("capataz-opencode-nokey");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var worker = new OpenCodeWorker(new OpenCodeOptions { Executable = exe }, environment: _ => null);

        var result = await RunAsync(worker, dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("OPENROUTER_API_KEY", result.FailureReason);
        Assert.Equal(FailureClass.ProviderAuthOrBilling, FailureClassifier.Classify(result.FailureReason).Class);
        Assert.False(File.Exists(Path.Combine(dir.Path, "calls.txt")));
    }

    [Theory]
    [InlineData("opencode: AI_APICallError: limit reached for free-models-per-day")]
    [InlineData("opencode: Rate limit exceeded: free-models-per-min")]
    public void OpenRouter_free_limits_are_classified_as_quota(string reason) =>
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(reason).Class);
}
