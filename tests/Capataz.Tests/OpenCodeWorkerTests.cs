using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

[Collection(FakeCliTimeLimitCollection.Name)]
public class OpenCodeWorkerTests
{
    /// <summary>
    /// Fake <c>opencode run --format json</c>: records each model in calls.txt and answers according to its name:
    /// "limited" gets a 429 of that model on stderr, "daily" the account's free-models-per-day 429, "dailylog119" that
    /// limit in the 1.19 log while OpenCode keeps retrying, "quotes" quotes the limit's name in its request and answer
    /// and succeeds, "asks" sends one request to the gateway and fails with its refusal, "missing" a ProviderModelNotFoundError, "denied" a 401; any other one succeeds and reports its
    /// arguments, stdin and key in the text part.
    /// </summary>
    private const string Script = """
        import fs from 'node:fs';
        import path from 'node:path';
        import { fileURLToPath } from 'node:url';
        const args = process.argv.slice(2);
        const db = process.env.OPENCODE_DB;
        if (args[0] === 'session') {
          // The database is only usable a moment after the file appears.
          fs.appendFileSync(db + '.created', 'x');
          setTimeout(() => fs.writeFileSync(db, 'ready'), 100);
        } else if (db && !fs.existsSync(db)) {
          console.error('Error: Unexpected error Failed query: CREATE TABLE `workspace`');
          process.exit(1);
        }
        const model = args[0] === 'session' ? 'session' : args[args.indexOf('-m') + 1];
        fs.appendFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), 'calls.txt'), model + '\n');
        const out = (type, part) => console.log(JSON.stringify({ type, part }));
        let input = '';
        process.stdin.on('data', (d) => (input += d));
        process.stdin.on('end', () => {
          if (args[0] === 'session') return;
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
          if (model.includes('locked') && fs.readFileSync('calls.txt', 'utf8').trim().split('\n').length < 2) {
            console.error(model.includes('pragma')
              ? "Error: Unexpected error, check log file at  for more details Failed to run the query 'PRAGMA journal_mode = WAL'"
              : 'Error: Unexpected error database is locked');
            process.exitCode = 1;
            return;
          }
          if (model.includes('asks')) {
            const { baseURL } = JSON.parse(process.env.OPENCODE_CONFIG_CONTENT).provider.openrouter.options;
            fetch(baseURL + '/chat/completions', { method: 'POST', body: JSON.stringify({ model: 'a/asks:free' }) })
              .then(async (r) => {
                console.error('AI_APICallError: ' + (await r.text()) + ' (status ' + r.status + ')');
                process.exitCode = 1;
              });
            return;
          }
          if (model.includes('looper')) {
            // Reads the same file for ever.
            const read = () => out('tool_use', { tool: 'read', state: { status: 'completed', input: { filePath: 'a.txt' }, output: 'same' } });
            for (let i = 0; i < 3; i++) read();
            setInterval(read, 200);
            return;
          }
          if (model.includes('longthinker') && !args.includes('--session')) {
            console.log(JSON.stringify({ type: 'step_finish', sessionID: 'ses_9', part: { reason: 'length', cost: 0,
              tokens: { total: 32100, input: 100, output: 0, reasoning: 32000 } } }));
            return;
          }
          if (model.includes('degraded')) {
            // OpenRouter passing on an upstream outage as a 400 (seen with Nvidia on 2026-12-21).
            console.log(JSON.stringify({ type: 'error', error: { name: 'APIError', data: {
              message: "[Nvidia] Function id '948fe171': DEGRADED function cannot be invoked", statusCode: 400,
              isRetryable: false } } }));
            process.exitCode = 1;
            return;
          }
          if (model.includes('dropped119')) {
            // A model the upstream no longer serves, as OpenCode 1.19 tells it (seen with Nvidia on 2026-12-24).
            console.error('timestamp=2026-12-24T23:48:19.199Z level=ERROR run=837af67f message="stream error"' +
              ' providerID=openrouter error.error="AI_APICallError: [Nvidia] Function \'8c5526a6\': Not found for account \'x\'"');
            console.log(JSON.stringify({ type: 'error', error: { name: 'UnknownError', data: {
              message: 'Unexpected server error. Check server logs for details.' } } }));
            process.exitCode = 1;
            return;
          }
          if (model.includes('gone')) {
            // The provider took the model down (seen with Nvidia on 2026-12-21, the day after the 400 above).
            console.log(JSON.stringify({ type: 'error', error: { name: 'APIError', data: {
              message: "[Nvidia] Function id '948fe171' version 'null': Specified function in account 'x' is not found",
              statusCode: 404, isRetryable: false } } }));
            process.exitCode = 1;
            return;
          }
          if (model.includes('overloaded')) {
            console.error('AI_APICallError: Provider returned error (status 502)');
            process.exitCode = 1;
            return;
          }
          if (model.includes('opencodefreelimit')) {
            console.error('timestamp=2026-12-26T18:22:05.904Z level=ERROR run=3256d1c9 message="stream error"' +
              ' providerID=opencode modelID=deepseek-v4.1-flash-free session.id=ses_1 agent=build mode=primary' +
              ' error.error="AI_APICallError: Free usage limit reached. Free models work in OpenCode (https://opencode.ai); subscribe to OpenCode Go to keep going"');
            setInterval(() => {}, 1000);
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
            out('text', { text: JSON.stringify({ args, input, key: process.env.OPENROUTER_API_KEY, db: process.env.OPENCODE_DB, worker: process.env.CAPATAZ_WORKER, config: process.env.OPENCODE_CONFIG_CONTENT }) });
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
        worker.RunAsync(dir, "Fix soma & keep \"quotes\"", TimeSpan.FromSeconds(60), line =>
        {
            lines?.Add(line);
            return ValueTask.CompletedTask;
        }, CancellationToken.None, settings);

    private static string[] Calls(string dir) => File.ReadAllLines(Path.Combine(dir, "calls.txt"));

    [Fact]
    public async Task Runs_that_start_together_wait_for_one_of_them_to_create_the_database()
    {
        using var dir = new TempDir("capataz-opencode");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var db = Path.Combine(dir.Path, "data", "opencode.db");
        var worker = new OpenCodeWorker(new OpenCodeOptions { Executable = exe, Models = ["openrouter/a/good:free"] },
            environment: _ => "test-key", databasePath: db);

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => RunAsync(worker, dir.Path)));

        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
        Assert.Equal("x", await File.ReadAllTextAsync(db + ".created"));
    }

    [Fact]
    public async Task An_answer_cut_at_the_output_limit_goes_on_in_the_same_session()
    {
        using var dir = new TempDir("capataz-opencode");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var worker = Worker(exe, "opencode/longthinker-free", "opencode/other-free");

        var result = await RunAsync(worker, dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["opencode/longthinker-free", "opencode/longthinker-free"], Calls(dir.Path));
        Assert.Contains("\"--session\",\"ses_9\"", result.FinalMessage, StringComparison.Ordinal);
        Assert.Contains("Go on from where you stopped", result.FinalMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_model_that_loops_gives_its_turn_to_the_next_free_one()
    {
        using var dir = new TempDir("capataz-opencode-loop");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        using var job = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true }, TimeProvider.System, _ => { });
        using var context = job.Enter();
        var detector = new StuckDetector();
        var activities = new WorkerActivityParser(completedOnly: true);

        // The paid model in between is not called because of a loop.
        var result = await Worker(exe, "opencode/looper-free", "opencode/paid", "opencode/good-free").RunAsync(
            dir.Path, "Fix soma", TimeSpan.FromSeconds(60), line =>
            {
                detector.Observe(line);
                if (line.Stream == OutputStream.StdOut && activities.Feed(line.Text) is { } activity)
                    detector.FeedActivity(activity);
                return ValueTask.CompletedTask;
            }, CancellationToken.None, new WorkerSettings("opencode/looper-free"));

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Null(detector.TriggeredReason);
        Assert.Equal(["opencode/looper-free", "opencode/good-free"], Calls(dir.Path));
        Assert.Contains("kept repeating", result.FinalMessage);
    }

    [Fact]
    public async Task Runs_at_the_same_time_start_on_different_models()
    {
        using var dir = new TempDir("capataz-opencode");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        string[] models = ["openrouter/a/one:free", "openrouter/a/two:free", "opencode/three-free"];
        var worker = Worker(exe, [models[0], "openrouter/openrouter/free", .. models[1..]]); // the router is the last resort

        await Task.WhenAll(models.Select(_ => RunAsync(worker, dir.Path)));
        Assert.Equal(models.Order(), Calls(dir.Path).Order());

        // Alone again, a run gets the first of the list.
        await RunAsync(worker, dir.Path);
        Assert.Equal(models[0], Calls(dir.Path)[^1]);
    }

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
    public async Task OpenCodeWorker_skips_quarantined_model_and_quarantines_on_not_found()
    {
        using var dir = new TempDir("capataz-opencode-gone");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var file = Path.Combine(dir.Path, "model-quarantine.json");
        // A new worker each time, as after a restart: only the file remembers.
        OpenCodeWorker New() => new(new OpenCodeOptions { Executable = exe, Models = ["openrouter/a/missing:free", "openrouter/a/good:free"] },
            environment: _ => "test-key", quarantine: new FileModelQuarantine(file));

        Assert.Equal(0, (await RunAsync(New(), dir.Path)).ExitCode);
        Assert.Equal(0, (await RunAsync(New(), dir.Path)).ExitCode);

        Assert.Equal(["openrouter/a/missing:free", "openrouter/a/good:free", "openrouter/a/good:free"], Calls(dir.Path));
        Assert.True(new FileModelQuarantine(file).IsQuarantined("openrouter", "a/missing:free", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_chat_runs_an_agent_that_only_reads()
    {
        using var dir = new TempDir("capataz-opencode-chat");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/good:free"), dir.Path, new WorkerSettings(ChatMode: true));

        var answer = JsonDocument.Parse(result.FinalMessage!).RootElement;
        var args = answer.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToList();
        Assert.Equal(["--agent", OpenCodeWorker.ChatAgent], args.TakeLast(2));
        var input = answer.GetProperty("input").GetString()!;
        Assert.Contains(WorkerPrompts.ReadOnly, input);
        Assert.DoesNotContain(WorkerPrompts.EditOnly, input);
        var permission = JsonDocument.Parse(answer.GetProperty("config").GetString()!).RootElement
            .GetProperty("agent").GetProperty(OpenCodeWorker.ChatAgent).GetProperty("permission");
        // The last rule that matches wins: the general one has to be the first.
        Assert.Equal("*", permission.EnumerateObject().First().Name);
        Assert.Equal("deny", permission.GetProperty("*").GetString());
        Assert.Equal(["read", "glob", "grep"], permission.EnumerateObject().Skip(1).Select(p => p.Name));
    }

    [Fact]
    public async Task The_environment_cleanup_keeps_the_variables_of_opencode()
    {
        using var dir = new TempDir("capataz-opencode-env");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var db = Path.Combine(dir.Path, "data", "opencode.db");
        var worker = new OpenCodeWorker(new OpenCodeOptions { Executable = exe, Models = ["openrouter/a/good:free"] },
            environment: _ => "test-key", databasePath: db);

        var result = await RunAsync(worker, dir.Path);

        var answer = JsonDocument.Parse(result.FinalMessage!).RootElement;
        Assert.Equal("test-key", answer.GetProperty("key").GetString());
        Assert.Equal(db, answer.GetProperty("db").GetString());
        Assert.Equal("1", answer.GetProperty("worker").GetString());
    }

    [Theory]
    [InlineData("openrouter/a/locked:free")]
    [InlineData("openrouter/a/locked-pragma:free")]
    public async Task A_locked_database_starts_the_same_model_again(string model)
    {
        using var dir = new TempDir("capataz-opencode-locked");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, model), dir.Path);

        Assert.Null(result.FailureReason);
        Assert.Equal(new[] { model, model }, Calls(dir.Path));
    }

    [Fact]
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
    public async Task A_provider_outage_reported_as_400_hands_over_to_the_next()
    {
        using var dir = new TempDir("capataz-opencode-degraded");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(
            Worker(exe, "openrouter/a/degraded:free", "openrouter/b/gone:free", "openrouter/d/dropped119:free", "openrouter/c/good:free"), dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/degraded:free", "openrouter/b/gone:free", "openrouter/d/dropped119:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    [Trait("Category", "Slow")]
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TestOpenRouterDailyLimitSkipsOtherFreeModelButUsesIndependentOpencodeProvider()
    {
        using var dir = new TempDir("quota-scope");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var result = await RunAsync(Worker(exe, "openrouter/a/daily:free", "openrouter/b/daily:free", "opencode/good"), dir.Path);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, Calls(dir.Path).Length);
        Assert.Equal("opencode/good", Calls(dir.Path)[1]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_daily_free_limit_of_every_model_is_an_exhausted_quota()
    {
        using var dir = new TempDir("capataz-opencode-daily-only");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(Worker(exe, "openrouter/a/daily:free", "openrouter/b/daily:free"), dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/daily:free" }, Calls(dir.Path));
        Assert.Contains("free-models-per-day", result.FailureReason);
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(result.FailureReason).Class);
    }

    [Fact]
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
    public async Task A_model_silent_before_its_first_event_is_stopped_at_the_short_limit()
    {
        using var dir = new TempDir("capataz-opencode-first-output");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        // With the idle limit off, only the limit of the first event can stop the silent model.
        var worker = new OpenCodeWorker(
            new OpenCodeOptions
            {
                Executable = exe, Models = ["openrouter/a/silent:free", "openrouter/c/good:free"],
                FirstOutputTimeoutSeconds = 5, IdleTimeoutSeconds = 0,
            },
            environment: name => name == "OPENROUTER_API_KEY" ? "test-key" : null);

        var result = await RunAsync(worker, dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal(new[] { "openrouter/a/silent:free", "openrouter/c/good:free" }, Calls(dir.Path));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Four_dead_models_end_the_list_even_with_a_quick_refusal_between_them()
    {
        using var dir = new TempDir("capataz-opencode-dead");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);

        var result = await RunAsync(
            Worker(exe,
                "openrouter/a/failing500:free",
                "openrouter/b/missing:free",
                "openrouter/c/failing500:free",
                "openrouter/d/failing500:free",
                "openrouter/e/failing500:free",
                "openrouter/f/good:free"), dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(new[] { "openrouter/a/failing500:free", "openrouter/b/missing:free", "openrouter/c/failing500:free", "openrouter/d/failing500:free", "openrouter/e/failing500:free" }, Calls(dir.Path));
        Assert.StartsWith("service unavailable:", result.FailureReason);
        Assert.Equal(FailureClass.TransientInfra, FailureClassifier.Classify(result.FailureReason).Class);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_model_cooling_down_is_not_called_while_another_is_healthy()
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

    [Fact]
    public async Task Without_the_api_key_only_the_models_of_openrouter_are_left_out()
    {
        using var dir = new TempDir("capataz-opencode-zen");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var worker = new OpenCodeWorker(
            new OpenCodeOptions { Executable = exe, Models = ["openrouter/a/good:free", "opencode/good-free"] }, environment: _ => null);

        var result = await RunAsync(worker, dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "opencode/good-free" }, Calls(dir.Path));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OpenCode_free_usage_limit_reached_marks_daily_exhausted_and_hands_over()
    {
        using var dir = new TempDir("capataz-opencode-freelimit");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var quota = Build.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var worker = new OpenCodeWorker(
            new OpenCodeOptions { Executable = exe, Models = ["opencode/opencodefreelimit-free"] },
            environment: name => name == "OPENROUTER_API_KEY" ? "test-key" : null,
            freeQuota: quota);

        var result = await RunAsync(worker, dir.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.True(quota.GetSnapshot("opencode", "opencode/opencodefreelimit-free").DailyExhausted);
        Assert.Equal(new ClassifiedFailure(FailureClass.QuotaExhausted, OpenCodeWorker.FreeAllowanceRetry), FailureClassifier.Classify(result.FailureReason));
        Assert.Equal(FailureCategory.Quota, FailureCategoryClassifier.Classify(result.FailureReason));

        var handoverQuota = Build.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var handoverWorker = new OpenCodeWorker(
            new OpenCodeOptions { Executable = exe, Models = ["opencode/opencodefreelimit-free", "openrouter/c/good:free"] },
            environment: name => name == "OPENROUTER_API_KEY" ? "test-key" : null,
            freeQuota: handoverQuota);

        var handover = await RunAsync(handoverWorker, dir.Path);

        Assert.Equal(0, handover.ExitCode);
        Assert.False(handover.TimedOut);
        Assert.True(handoverQuota.GetSnapshot("opencode", "opencode/opencodefreelimit-free").DailyExhausted);
    }

    [Theory]
    [InlineData("opencode/good-free", 0)]
    [InlineData(null, 1)]
    [Trait("Category", "Slow")]
    public async Task At_the_cap_of_the_job_on_openrouter_the_run_goes_on_in_another_provider(string? other, int expectedPauses)
    {
        using var dir = new TempDir("capataz-opencode-cap");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        // So few calls in the day that the reserve leaves none to this job: nothing is sent.
        var settings = new CapatazOptions();
        settings.OpenRouter.DailyFreeLimit = 4;
        var quota = Build.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(settings));
        using var gateway = Build.OpenRouterGateway(quota, TimeProvider.System);
        var worker = new OpenCodeWorker(
            new OpenCodeOptions { Executable = exe, Models = other is null ? ["openrouter/a/asks:free"] : ["openrouter/a/asks:free", other] },
            environment: name => name == "OPENROUTER_API_KEY" ? "test-key" : null, gateway: gateway, freeQuota: quota);
        var pauses = 0;
        using var job = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true },
            TimeProvider.System, _ => pauses++);
        using var context = job.Enter();

        WorkerResult? result = null;
        var stopped = await Record.ExceptionAsync(async () => result = await RunAsync(worker, dir.Path));

        Assert.Equal(expectedPauses, pauses);
        Assert.Equal(other is null ? ["openrouter/a/asks:free"] : ["openrouter/a/asks:free", other], Calls(dir.Path));
        Assert.Equal(other is null, stopped is OperationCanceledException);
        Assert.Equal(other is null ? null : 0, result?.ExitCode);
        // The cap is of this job: the other jobs may still call the model.
        Assert.False(quota.GetSnapshot("openrouter", "a/asks:free").DailyExhausted);
    }

    [Theory]
    [InlineData("opencode: AI_APICallError: limit reached for free-models-per-day")]
    [InlineData("opencode: Rate limit exceeded: free-models-per-min")]
    [InlineData("AI_APICallError: Free usage limit reached. Subscribe to OpenCode Go")]
    public void OpenRouter_free_limits_are_classified_as_quota(string reason) =>
        Assert.Equal(FailureClass.QuotaExhausted, FailureClassifier.Classify(reason).Class);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Exhausted_account_skips_all_free_models_until_reset()
    {
        using var dir = new TempDir("capataz-daily-repeat");
        var exe = await CreateFakeOpenCodeAsync(dir.Path);
        var worker = Worker(exe, "openrouter/a/daily:free", "openrouter/b/daily:free");
        var first = await RunAsync(worker, dir.Path);
        var second = await RunAsync(worker, dir.Path);
        Assert.NotEqual(0, first.ExitCode);
        Assert.NotEqual(0, second.ExitCode);
        Assert.Contains("free-models-per-day", second.FailureReason);
        Assert.Single(Calls(dir.Path));
    }
}
