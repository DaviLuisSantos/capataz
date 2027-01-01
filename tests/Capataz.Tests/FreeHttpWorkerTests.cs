using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Contracts;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class FreeHttpWorkerTests
{
    private const string First = "openrouter/a/first:free";
    private const string Second = "openrouter/b/second:free";

    [Fact]
    public async Task FreeHttpWorker_executes_tool_call_and_fails_over_on_429()
    {
        using var dir = new TempDir("capataz-free-http");
        var file = Path.Combine(dir.Path, "a.txt");
        File.WriteAllText(file, "one\r\ntwo\r\n");
        var anchor = AnchoredFileEditor.FormatWithAnchors("one\ntwo\n").Split('\n')[1].Split('|')[0];
        // The first model is limited on the first call; the second one reads, edits and ends.
        var api = new ScriptedApi(
            (HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}"""),
            (HttpStatusCode.OK, Call("read_file", new { path = "a.txt" })),
            (HttpStatusCode.OK, Call("edit_file", new { path = "a.txt", start = anchor, end = anchor, new_text = "TWO" })),
            (HttpStatusCode.OK, Say("done")));
        var checks = 0;

        var result = await RunAsync(api, dir.Path, new WorkerSettings(CompileCheck: _ => Task.FromResult(++checks > 0 ? "compile: ok" : "")));

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal("one\r\nTWO\r\n", File.ReadAllText(file));
        Assert.Equal(["a/first:free", "b/second:free", "b/second:free", "b/second:free"], api.Models);
        Assert.Equal("done", result.FinalMessage);
        Assert.Equal((4, 1), (result.ApiCalls!.Requests, result.ApiCalls.RateLimitHits));
        Assert.Equal(1, checks);
        Assert.Contains("compile: ok", api.Bodies[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Under_the_job_cap_a_429_moves_on_and_pauses_only_when_no_model_is_left(bool allLimited)
    {
        using var dir = new TempDir("capataz-free-http-cap");
        var limited = (HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""");
        var api = new ScriptedApi(limited, allLimited ? limited : (HttpStatusCode.OK, Say("done")));
        var pauses = new List<string>();
        var quota = Build.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(Options()), null, TimeProvider.System);
        using var job = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true }, TimeProvider.System, pauses.Add);
        using var context = job.Enter();

        var result = await RunAsync(api, dir.Path, new WorkerSettings(), quota);

        Assert.Equal(["a/first:free", "b/second:free"], api.Models);
        Assert.Equal((allLimited, allLimited ? 1 : 0), (result.Cancelled, pauses.Count));
        Assert.Equal(allLimited, job.Previous?.ResumeAt > DateTimeOffset.UtcNow);
        Assert.Equal(allLimited ? null : "done", result.FinalMessage);
    }

    [Fact]
    public async Task The_job_cap_still_ends_the_run_with_a_pause()
    {
        using var dir = new TempDir("capataz-free-http-ceiling");
        var api = new ScriptedApi([.. Enumerable.Range(0, 5).Select(i => (HttpStatusCode.OK, Call("read_file", new { path = $"{i}.txt" })))]);
        var pauses = new List<string>();
        var options = Options();
        var quota = Build.FreeQuotaTracker(Microsoft.Extensions.Options.Options.Create(options), null, TimeProvider.System);
        var daily = quota.GetSnapshot("openrouter", null).DailyRequestLimit!.Value;
        using var job = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"),
            new FreeCallOptions { Enabled = true, ReservePercent = 100 - (200 + daily - 1) / daily }, TimeProvider.System, pauses.Add);
        using var context = job.Enter();

        var result = await RunAsync(api, dir.Path, new WorkerSettings(), quota);

        Assert.True(result.Cancelled);
        Assert.Equal(2, api.Models.Count);
        Assert.Contains("sessão 2/2", Assert.Single(pauses));
    }

    [Fact]
    public async Task A_run_cannot_end_on_a_broken_build_without_a_try_to_fix_it()
    {
        using var dir = new TempDir("capataz-free-http-build");
        var api = new ScriptedApi(
            (HttpStatusCode.OK, Call("write_file", new { path = "a.cs", content = "class" })),
            (HttpStatusCode.OK, Say("done")),
            (HttpStatusCode.OK, Say("not mine")));

        var result = await RunAsync(api, dir.Path, new WorkerSettings(
            CompileCheck: _ => Task.FromResult($"{FreeHttpWorker.CompileFailed}\na.cs(1,6): error CS1001")));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("not mine", result.FinalMessage);
        Assert.Contains("CS1001", api.Bodies[1]);
        Assert.Contains("Not done yet", api.Bodies[2]);
    }

    [Theory]
    [InlineData("../out.txt")]
    [InlineData(".git/hooks/pre-commit")]
    [InlineData(".git./config")]
    public async Task It_writes_only_in_the_files_of_the_worktree(string path)
    {
        using var dir = new TempDir("capataz-free-http-path");
        var api = new ScriptedApi((HttpStatusCode.OK, Call("write_file", new { path, content = "x" })), (HttpStatusCode.OK, Say("ok")));

        await RunAsync(api, dir.Path, new WorkerSettings());

        Assert.Contains("Tool error", api.Bodies[^1]);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }

    [Fact]
    public void Only_free_models_of_providers_with_a_key_are_called()
    {
        var options = Options();
        options.FreeHttp.Models = ["openrouter/a/paid", "groq/openai/gpt-oss-120b", First, "nowhere/x"];

        Assert.Equal([First], FreeHttpWorker.Routes(options, Env).Select(r => r.Id));

        options.OpenAiCompatible["groq"].Enabled = true;
        var routes = FreeHttpWorker.Routes(options, _ => "key");
        Assert.Equal(["groq/openai/gpt-oss-120b", First], routes.Select(r => r.Id));
        Assert.Equal("openai/gpt-oss-120b", routes[0].Model);
    }

    [Fact]
    public async Task A_file_in_another_encoding_is_refused_and_not_damaged()
    {
        using var dir = new TempDir("capataz-free-http-ansi");
        var file = Path.Combine(dir.Path, "a.pas");
        byte[] ansi = [.. "// Op"u8, 0xE7, 0xE3, .. "o\nx := 1;\n"u8];
        File.WriteAllBytes(file, ansi);
        var api = new ScriptedApi(
            (HttpStatusCode.OK, Call("edit_file", new { path = "a.pas", old_text = "1", new_text = "2" })), (HttpStatusCode.OK, Say("ok")));

        await RunAsync(api, dir.Path, new WorkerSettings());

        Assert.Equal(ansi, File.ReadAllBytes(file));
        Assert.Contains("not UTF-8", api.Bodies[^1]);
    }

    [Fact]
    public async Task What_the_prompt_showed_can_be_edited_without_reading_the_file()
    {
        using var dir = new TempDir("capataz-free-http-packet");
        var file = Path.Combine(dir.Path, "a.txt");
        File.WriteAllText(file, "one\ntwo\nthree\n");
        var anchor = AnchoredFileEditor.FormatWithAnchors("one\ntwo\nthree\n").Split('\n')[1].Split('|')[0];
        // The prompt numbers the lines without the hash: the text is enough, and a bare number is answered with the anchors.
        var api = new ScriptedApi(
            (HttpStatusCode.OK, Call("edit_file", new { path = "a.txt", old_text = "one", new_text = "ONE" })),
            (HttpStatusCode.OK, Call("edit_file", new { path = "a.txt", start = 2, end = "2", new_text = "TWO" })),
            (HttpStatusCode.OK, Say("done")));

        await RunAsync(api, dir.Path, new WorkerSettings());

        Assert.Equal("ONE\ntwo\nthree\n", File.ReadAllText(file));
        Assert.Contains("old_text", JsonDocument.Parse(api.Bodies[0]).RootElement.GetProperty("tools").GetRawText());
        Assert.Contains($"{anchor}| two", api.Bodies[^1]);
    }

    [Fact]
    public async Task Bare_line_numbers_are_taken_only_while_the_file_is_as_it_was_shown()
    {
        using var dir = new TempDir("capataz-free-http-bare");
        var file = Path.Combine(dir.Path, "a.txt");
        File.WriteAllText(file, "one\ntwo\nthree\n");
        var api = new ScriptedApi(
            (HttpStatusCode.OK, Call("edit_file", new { path = "a.txt", start = 1, end = "1| one", new_text = "ONE\nmore" })),
            // Line 2 is another now: by its old number the wrong line would go away.
            (HttpStatusCode.OK, Call("edit_file", new { path = "a.txt", start = "2", end = "2", new_text = "TWO" })),
            (HttpStatusCode.OK, Say("done")));

        var lines = new List<string>();
        await RunAsync(api, dir.Path, new WorkerSettings(), progress: lines);

        // Only what changed a file counts as progress.
        Assert.Equal([true, false], lines.Where(l => l.Contains("tool_call_update"))
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("changed").GetBoolean()));
        Assert.Equal("ONE\nmore\ntwo\nthree\n", File.ReadAllText(file));
        Assert.Contains("Nothing changed", api.Bodies[^1]);
    }

    [Fact]
    public async Task A_cut_answer_goes_on_and_failures_count_only_in_a_row()
    {
        using var dir = new TempDir("capataz-free-http-cut");
        var down = (HttpStatusCode.ServiceUnavailable, "{}");
        var half = Event(new { content = "I will now" });
        // Each model fails three times in all, but never three times in a row.
        var api = new ScriptedApi(down, down, (HttpStatusCode.OK, Call("list_files", new { path = "" })), down, down,
            (HttpStatusCode.OK, Call("list_files", new { path = "x" })), (HttpStatusCode.OK, half), down,
            (HttpStatusCode.OK, """data: {"choices":[{"delta":{"content":"part"},"finish_reason":"length"}]}""" + "\n\n"),
            (HttpStatusCode.OK, Say("done")));

        var result = await RunAsync(api, dir.Path, new WorkerSettings());

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal("done", result.FinalMessage);
        Assert.Contains("was cut", api.Bodies[^1]);
    }

    [Fact]
    public async Task Calls_without_an_index_are_kept_apart()
    {
        using var dir = new TempDir("capataz-free-http-index");
        static string Part(string id, string name) => Event(new
        {
            tool_calls = new[] { new { id, function = new { name = "write_file", arguments = JsonSerializer.Serialize(new { path = name, content = name }) } } },
        });
        var api = new ScriptedApi((HttpStatusCode.OK, Part("c1", "a") + Part("c2", "b") + "data: [DONE]\n\n"), (HttpStatusCode.OK, Say("ok")));

        await RunAsync(api, dir.Path, new WorkerSettings());

        Assert.Equal(["a", "b"], Directory.GetFiles(dir.Path).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData("free-http: no answer for 15s (openrouter/a:free)", FailureClass.TransientInfra)]
    [InlineData("free-http: HTTP 429: slow down (openrouter/a:free)", FailureClass.RateLimited)]
    public void What_it_says_when_it_gives_up_is_about_the_provider(string reason, FailureClass expected) =>
        Assert.Equal(expected, FailureClassifier.Classify(reason).Class);

    private static string? Env(string name) => name == "OPENROUTER_API_KEY" ? "key" : null;

    private static CapatazOptions Options()
    {
        var options = new CapatazOptions { FreeHttp = new FreeHttpOptions { Enabled = true, Models = [First, Second] } };
        options.OpenRouter.Enabled = true;
        return options;
    }

    private static Task<WorkerResult> RunAsync(ScriptedApi api, string dir, WorkerSettings settings, IFreeQuotaTracker? quota = null, List<string>? progress = null) =>
        new FreeHttpWorker(Options(), TimeProvider.System, quota ?? new Quota(), new NoQuarantine(), Env, new HttpClient(api)).RunAsync(
            dir, "Change the second line", TimeSpan.FromSeconds(30), line => { progress?.Add(line.Text); return ValueTask.CompletedTask; }, CancellationToken.None, settings);

    /// <summary>A tool call in two pieces, as the servers stream it.</summary>
    private static string Call(string name, object arguments)
    {
        var json = JsonSerializer.Serialize(arguments);
        return Event(new { tool_calls = new[] { new { index = 0, id = "c1", function = new { name, arguments = json[..5] } } } })
            + Event(new { tool_calls = new[] { new { index = 0, function = new { arguments = json[5..] } } } }) + "data: [DONE]\n\n";
    }

    private static string Say(string text) => Event(new { content = text }) + "data: [DONE]\n\n";

    private static string Event(object delta) => $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta } } })}\n\n";

    private sealed class ScriptedApi(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public List<string> Models { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            Models.Add(doc.RootElement.GetProperty("model").GetString()!);
            Bodies.Add(body);
            var (status, text) = answers[Bodies.Count - 1];
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(text, Encoding.UTF8, status == HttpStatusCode.OK ? "text/event-stream" : "application/json"),
            };
        }
    }

    private sealed class NoQuarantine : IModelQuarantine
    {
        public bool IsQuarantined(string provider, string model, DateTimeOffset now) => false;
        public void Quarantine(string provider, string model, TimeSpan duration, string reason, DateTimeOffset now) { }
        public void Clear(string provider, string model) { }
    }

    private sealed class Quota : IFreeQuotaTracker
    {
        public FreeQuotaGateResult CanAccept(string provider, string? model = null, long estimatedInputTokens = 0) => new(true, null, null);
        public void RecordAttempt(string provider, string? model, long inputTokens, bool rateLimited, bool dailyExhausted, int? cooldownSeconds = null) { }
        public void SyncProviderDailyUsage(string provider, int usedRequestsToday, int? dailyLimit = null) { }
        public FreeQuotaSnapshot GetSnapshot(string provider, string? model = null) => throw new NotSupportedException();
        public IReadOnlyList<FreeQuotaSnapshot> GetAllSnapshots() => [];
    }
}
