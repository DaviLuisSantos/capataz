using System.Threading.Channels;
using Capataz.Core;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class DiffCriticTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    [Fact]
    public void ChooseProvider_swaps_to_fallback_when_primary_matches_executed_worker()
    {
        var opts = new CriticOptions { Provider = "codex", FallbackProvider = "claude" };

        Assert.Equal("codex", DiffCritic.ChooseProvider("dsh", opts));
        Assert.Equal("claude", DiffCritic.ChooseProvider("codex", opts));
    }

    [Theory]
    [InlineData("acp-gpt", "codex", "claude", "claude")]   // primary of the same family: fallback of another one
    [InlineData("dsh", "codex", "claude", "codex")]        // primary of another family: kept
    [InlineData("acp-gpt", "codex", "other-gpt", "codex")] // fallback of the same family: rule by name
    [InlineData("codex", "codex", "other-gpt", "other-gpt")]
    [InlineData("acp-gpt", "codex", null, "codex")]
    public void ChooseProvider_prefers_a_reviewer_of_another_family(
        string executed, string primary, string? fallback, string expected)
    {
        var opts = new CriticOptions { Provider = primary, FallbackProvider = fallback! };
        static string FamilyOf(string worker) => worker switch
        {
            "codex" or "acp-gpt" or "other-gpt" => "openai",
            "claude" => "anthropic",
            _ => worker,
        };

        Assert.Equal(expected, DiffCritic.ChooseProvider(executed, opts, FamilyOf));
    }

    private const string CodeSection = "diff --git a/src/App.cs b/src/App.cs\n--- a/src/App.cs\n+++ b/src/App.cs\n@@ -1 +1 @@\n-old\n+new\n";

    [Fact]
    public void BuildPrompt_drops_lockfiles_and_generated_files_and_names_them()
    {
        var lockfile = "diff --git a/package-lock.json b/package-lock.json\n--- a/package-lock.json\n+++ b/package-lock.json\n@@ -1 +1 @@\n"
            + string.Concat(Enumerable.Repeat("+  \"resolved\": \"x\",\n", 2000));
        var generated = "diff --git a/obj/Debug/x.cs b/obj/Debug/x.cs\n--- a/obj/Debug/x.cs\n+++ b/obj/Debug/x.cs\n@@ -1 +1 @@\n+x\n"
            + "diff --git a/src/wwwroot/app.js b/src/wwwroot/app.js\n--- a/src/wwwroot/app.js\n+++ b/src/wwwroot/app.js\n@@ -1 +1 @@\n+y\n"
            + "diff --git a/lib/util.min.js b/lib/util.min.js\n--- a/lib/util.min.js\n+++ b/lib/util.min.js\n@@ -1 +1 @@\n+z\n"
            + "diff --git a/src/Api.g.cs b/src/Api.g.cs\n--- a/src/Api.g.cs\n+++ b/src/Api.g.cs\n@@ -0,0 +1 @@ // <generated>\n+q\n";

        var prompt = DiffCritic.BuildPrompt(
            new CriticRequest("/repo", "Fix it", lockfile + CodeSection + generated, "codex"), 24000);

        Assert.Contains("+new", prompt);
        Assert.DoesNotContain("resolved", prompt);
        Assert.DoesNotContain("+y", prompt);
        Assert.DoesNotContain("+q", prompt);
        Assert.Contains("package-lock.json", prompt);
        Assert.Contains("obj/Debug/x.cs", prompt);
        Assert.Contains("src/wwwroot/app.js", prompt);
        Assert.Contains("lib/util.min.js", prompt);
        Assert.Contains("src/Api.g.cs", prompt);
        Assert.DoesNotContain("truncated", prompt);
    }

    [Fact]
    public void BuildPrompt_flags_modified_existing_tests_as_blocking_unless_justified()
    {
        var prompt = DiffCritic.BuildPrompt(
            new CriticRequest("/repo", "Fix it", CodeSection, "codex", ModifiedTests: ["tests/FooTests.cs"]), 2000);

        Assert.Contains("tests/FooTests.cs", prompt);
        Assert.Contains("blocking", prompt);
        Assert.Contains("existing tests", prompt, StringComparison.OrdinalIgnoreCase);

        var clean = DiffCritic.BuildPrompt(new CriticRequest("/repo", "Fix it", CodeSection, "codex", ModifiedTests: []), 2000);
        Assert.DoesNotContain("Existing tests were changed", clean);
    }

    [Fact]
    public void BuildPrompt_keeps_the_code_visible_when_a_big_lockfile_comes_first()
    {
        var lockfile = "diff --git a/yarn.lock b/yarn.lock\n--- a/yarn.lock\n+++ b/yarn.lock\n@@ -1 +1 @@\n"
            + string.Concat(Enumerable.Repeat("+dependency\n", 5000));

        var prompt = DiffCritic.BuildPrompt(new CriticRequest("/repo", "Fix it", lockfile + CodeSection, "codex"), 2000);

        Assert.Contains("+new", prompt);
        Assert.DoesNotContain("truncated", prompt);
    }

    [Fact]
    public void A_diff_over_the_limit_is_reviewed_in_parts_and_what_does_not_fit_is_named()
    {
        static string File(string name, int lines) =>
            $"diff --git a/{name} b/{name}\n--- a/{name}\n+++ b/{name}\n@@ -0,0 +1,{lines} @@\n"
            + string.Concat(Enumerable.Range(0, lines).Select(i => $"+{name} line {i};\n"));
        var diff = File("small.cs", 5) + File("big.cs", 200) + File("last.cs", 5);

        var prompts = DiffCritic.BuildPrompts(new CriticRequest("/repo", "Fix it", diff, "codex"), 2000, out var unreviewed);

        Assert.Empty(unreviewed);
        Assert.True(prompts.Count > 1);
        var all = string.Concat(prompts.Select(p => p.Prompt));
        Assert.All(Enumerable.Range(0, 200), i => Assert.Contains($"+big.cs line {i};", all));
        Assert.Contains("+last.cs line 4;", prompts[^1].Prompt);
        Assert.All(prompts, p => Assert.Contains("- small.cs", p.Prompt)); // every part knows the files of the whole change

        DiffCritic.BuildPrompts(new CriticRequest("/repo", "Fix it", File("huge.cs", 2000) + diff, "codex"), 2000, out unreviewed);
        Assert.Contains("last.cs", unreviewed);
    }

    [Fact]
    public void FilterDiff_keeps_a_diff_without_generated_files_as_it_came()
    {
        Assert.Equal(CodeSection, DiffCritic.FilterDiff(CodeSection, out var omitted));
        Assert.Empty(omitted);
    }

    [Fact]
    public void ParseReview_reads_findings_from_json_or_fenced_envelope()
    {
        var raw = """
            ```json
            {
              "approved": false,
              "summary": "Missing null check",
              "findings": [
                { "severity": "blocking", "file": "src/App.cs", "message": "NullReferenceException possible" },
                { "severity": "note", "file": "", "message": "Consider renaming helper" }
              ]
            }
            ```
            """;

        var parsed = DiffCritic.ParseReview(raw, "codex", 420);

        Assert.NotNull(parsed);
        Assert.False(parsed.Approved);
        Assert.Equal("codex", parsed.Provider);
        Assert.Equal(420, parsed.DurationMs);
        Assert.Equal("Missing null check", parsed.Summary);
        Assert.Equal(2, parsed.Findings.Count);
        Assert.Equal(("blocking", "src/App.cs", "NullReferenceException possible"),
            (parsed.Findings[0].Severity, parsed.Findings[0].File, parsed.Findings[0].Message));
    }

    [Fact]
    public async Task JobRunner_runs_critic_when_Review_flag_is_true_and_stores_CriticFinished()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();

        var critic = new FakeCritic(new CriticReview(
            false,
            "Found one issue",
            [new CriticFinding("warning", "a.txt", "Add trailing newline")],
            "codex",
            150));

        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Add a.txt", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = ["fake"],
            Review = true,
        });

        var runner = h.CreateJobRunner(new FakeLead(), critic: critic);
        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Single(critic.Calls);
        Assert.Contains("a.txt", critic.Calls[0].Diff);
        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.True(state.Review);
        Assert.NotNull(state.ReviewResult);
        Assert.Equal("Found one issue", state.ReviewResult.Summary);
        Assert.Single(state.ReviewResult.Findings);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_job_that_turned_the_review_off_is_not_reviewed_with_the_critic_on_by_default()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Critic.Enabled = true;
        var critic = new FakeCritic(new CriticReview(true, "ok", [], "codex", 1));
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { SkipPlan = true, AllowedWorkers = ["fake"], ReviewOff = true });

        await h.CreateJobRunner(new FakeLead(), critic: critic)
            .RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Empty(critic.Calls);
        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.True(state.ReviewOff);
    }

    [Fact]
    public async Task Disabled_worker_is_skipped_by_diff_critic()
    {
        using var dir = new TempDir("capataz-critic-disabled");
        var options = new CapatazOptions
        {
            Workers = { ["codex"] = new WorkerEntryOptions { Enabled = false } },
        };
        options.Critic.Provider = "codex";
        options.Critic.FallbackProvider = "";
        var critic = Build.DiffCritic(Microsoft.Extensions.Options.Options.Create(options));

        var review = await critic.ReviewAsync(new CriticRequest(dir.Path, "Fix it", CodeSection, "dsh"), CancellationToken.None);

        Assert.Null(review);
    }

    [Fact]
    public async Task Provider_exception_records_failure_in_health()
    {
        using var dir = new TempDir("capataz-critic-health");
        var options = new CapatazOptions();
        options.Critic.Provider = "ollama";
        options.Critic.FallbackProvider = "";
        var health = new FakeHealth();
        var critic = Build.DiffCritic(
            Microsoft.Extensions.Options.Options.Create(options),
            health: health,
            ollama: new ThrowingOllama());

        var review = await critic.ReviewAsync(new CriticRequest(dir.Path, "Fix it", CodeSection, "dsh"), CancellationToken.None);

        Assert.Null(review);
        Assert.Contains(health.Failures, f => f.Worker == "ollama");
        Assert.Empty(health.Successes);
    }

    [Fact]
    public async Task A_critic_without_a_login_says_so_also_when_it_is_not_called_again()
    {
        using var dir = new TempDir("capataz-critic-login");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "out.json"),
            """{"type":"result","is_error":true,"result":"Login expired · Run /login to sign in again, or re-authenticate your Anthropic profile"}""");
        var windows = OperatingSystem.IsWindows();
        var exe = Path.Combine(dir.Path, windows ? "claude.cmd" : "claude.sh");
        await File.WriteAllTextAsync(exe, windows
            ? "@type \"%~dp0out.json\"\r\n@echo x>>\"%~dp0calls.txt\"\r\n@exit /b 1\r\n"
            : "#!/bin/sh\ncat \"$(dirname \"$0\")/out.json\"\necho x >> \"$(dirname \"$0\")/calls.txt\"\nexit 1\n");
        if (!windows)
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = Microsoft.Extensions.Options.Options.Create(new CapatazOptions());
        options.Value.Critic.Provider = "claude";
        options.Value.Critic.FallbackProvider = "";
        options.Value.Critic.Executable = exe;
        var critic = Build.DiffCritic(options, health: new WorkerHealthTracker(options, TimeProvider.System, null!, null!));
        var reasons = new List<string>();
        var request = new CriticRequest(dir.Path, "Fix it", CodeSection, "dsh", OnNoReview: reasons.Add);

        Assert.Null(await critic.ReviewAsync(request, CancellationToken.None));
        Assert.Null(await critic.ReviewAsync(request, CancellationToken.None));

        Assert.Equal([WorkerFailures.ClaudeLoginExpired, WorkerFailures.ClaudeLoginExpired], reasons);
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(dir.Path, "calls.txt")));
    }

    [Fact]
    public async Task Later_parts_are_reviewed_at_the_same_time()
    {
        using var dir = new TempDir("capataz-critic-parallel");
        var ollama = new HeldOllama();
        var review = FourPartReview(ollama, dir);

        var probe = await ollama.Calls.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.Equal(0, ollama.Calls.Count); // nothing else starts before the probe answers
        Answer(probe);
        var later = new List<HeldCall>();
        for (var i = 0; i < 3; i++)
            later.Add(await ollama.Calls.ReadAsync().AsTask().WaitAsync(TestTimeout));
        Assert.Equal(3, ollama.Peak);
        foreach (var call in Enumerable.Reverse(later))
            Answer(call);

        var result = await review.WaitAsync(TestTimeout);

        Assert.Equal(["part 1", "part 2", "part 3", "part 4"], result!.Findings.Select(f => f.Message));

        static void Answer(HeldCall call)
        {
            var part = call.Prompt.Split("## Part ")[1][..1];
            call.Response.SetResult(new OllamaResponse(
                $$"""{"approved":true,"summary":"","findings":[{"severity":"note","file":"","message":"part {{part}}"}]}""",
                null, 1, null));
        }
    }

    [Fact]
    public async Task A_provider_that_is_out_costs_one_call()
    {
        using var dir = new TempDir("capataz-critic-out");
        var ollama = new HeldOllama();
        var review = FourPartReview(ollama, dir);

        var probe = await ollama.Calls.ReadAsync().AsTask().WaitAsync(TestTimeout);
        probe.Response.SetResult(new OllamaResponse("", null, 1, null));

        Assert.Null(await review.WaitAsync(TestTimeout));
        Assert.Equal(0, ollama.Calls.Count);
    }

    [Fact]
    public async Task The_fallback_reviews_when_the_first_critic_is_called_and_gives_no_review()
    {
        using var dir = new TempDir("capataz-critic-fallback");
        var options = new CapatazOptions();
        (options.Critic.Provider, options.Critic.Model, options.Critic.FallbackProvider) = ("ollama", "small", "claude");
        var reserve = new FakeCompletion("claude", """{"approved":true,"summary":"ok","findings":[]}""");
        var critic = Build.DiffCritic(Microsoft.Extensions.Options.Options.Create(options),
            completions: new TextCompletionRegistry([new FakeCompletion("ollama"), reserve]));

        var review = await critic.ReviewAsync(new CriticRequest(dir.Path, "Fix it", CodeSection, "opencode"), CancellationToken.None);

        Assert.Equal("claude", review?.Provider);
        Assert.NotEqual("small", reserve.Request?.Model);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reserve_without_its_executable_is_not_called_and_the_reason_is_told_when_nobody_reviews(bool primaryRuns)
    {
        using var dir = new TempDir("capataz-critic-no-exe");
        var options = new CapatazOptions();
        (options.Critic.Provider, options.Critic.FallbackProvider) = ("gemini", "claude");
        var health = new FakeHealth();
        var critic = Build.DiffCritic(Microsoft.Extensions.Options.Options.Create(options), health: health,
            completions: new TextCompletionRegistry(
            [
                new FakeCompletion("gemini", """{"approved":true,"summary":"ok","findings":[]}""", available: primaryRuns),
                new ClaudeCompletion("no-such-claude"),
            ]));
        var reasons = new List<string>();

        // The worker is the first critic too, so the reserve is chosen.
        var review = await critic.ReviewAsync(
            new CriticRequest(dir.Path, "Fix it", CodeSection, "gemini", OnNoReview: reasons.Add), CancellationToken.None);

        Assert.Equal(primaryRuns ? "gemini" : null, review?.Provider);
        Assert.Equal(primaryRuns ? [] : ["claude: executable 'no-such-claude' was not found on PATH; gemini: not configured"], reasons);
        Assert.Empty(health.Failures);
    }

    /// <summary>A review whose diff takes four parts: each file fits in one and no two fit together.</summary>
    private static Task<CriticReview?> FourPartReview(IOllamaClient ollama, TempDir dir)
    {
        var options = new CapatazOptions();
        options.Critic.Provider = "ollama";
        options.Critic.FallbackProvider = "";
        options.Critic.MaxDiffChars = 200;
        options.Critic.MaxParallelParts = 3;
        var diff = string.Concat(Enumerable.Range(1, 4).Select(i =>
            $"diff --git a/f{i}.cs b/f{i}.cs\n--- a/f{i}.cs\n+++ b/f{i}.cs\n@@ -0,0 +1 @@\n+{new string('x', 100)}\n"));
        var critic = Build.DiffCritic(Microsoft.Extensions.Options.Options.Create(options), ollama: ollama);
        return critic.ReviewAsync(new CriticRequest(dir.Path, "Fix it", diff, "dsh"), CancellationToken.None);
    }

    [Fact]
    public async Task ReviewAsync_supports_registered_acp_worker_provider()
    {
        using var dir = new TempDir("capataz-critic-acp");
        var scriptPath = Path.Combine(dir.Path, "acp-critic.mjs");
        await File.WriteAllTextAsync(scriptPath, """
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
              } else if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 's1' } }));
              } else if (msg.method === 'session/prompt') {
                const payload = JSON.stringify({ approved: true, summary: 'Looks good', findings: [] });
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: payload } } }
                }));
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
                process.exit(0);
              }
            });
            """);

        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-acp.cmd");
            await File.WriteAllTextAsync(exe, "@echo off\r\nnode \"%~dp0acp-critic.mjs\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-acp.sh");
            await File.WriteAllTextAsync(exe, "#!/bin/sh\nexec node \"$(dirname \"$0\")/acp-critic.mjs\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var options = new CapatazOptions();
        options.AcpWorkers["agy-gemini"] = new AcpWorkerOptions { Executable = exe, Enabled = true };
        options.Critic.Provider = "agy-gemini";
        options.Critic.FallbackProvider = "";
        var acpWorker = new AcpWorker("agy-gemini", options.AcpWorkers["agy-gemini"]);
        var registry = new WorkerRegistry([acpWorker]);
        var critic = Build.DiffCritic(Microsoft.Extensions.Options.Options.Create(options), workers: registry);

        var review = await critic.ReviewAsync(new CriticRequest(dir.Path, "Fix it", CodeSection, "opencode"), CancellationToken.None);

        Assert.NotNull(review);
        Assert.True(review!.Approved);
        Assert.Equal("agy-gemini", review.Provider);
        Assert.Equal("Looks good", review.Summary);
    }

    private sealed record HeldCall(string Prompt, TaskCompletionSource<OllamaResponse> Response);

    /// <summary>Each call waits until the test answers it; <see cref="Peak"/> is the most that waited at once.</summary>
    private sealed class HeldOllama : IOllamaClient
    {
        private readonly Channel<HeldCall> _calls = Channel.CreateUnbounded<HeldCall>();
        private int _inFlight;

        public bool IsEnabled => true;
        public string Model => "x";
        public int Peak { get; private set; }
        public ChannelReader<HeldCall> Calls => _calls.Reader;

        public async Task<OllamaResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null)
        {
            var call = new HeldCall(prompt, new(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (_calls)
                Peak = Math.Max(Peak, ++_inFlight);
            _calls.Writer.TryWrite(call);
            var response = await call.Response.Task;
            lock (_calls)
                _inFlight--;
            return response;
        }
    }

    private sealed class ThrowingOllama : IOllamaClient
    {
        public bool IsEnabled => true;
        public string Model => "x";

        public Task<OllamaResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null) =>
            throw new InvalidOperationException("429 rate limit");
    }

    private sealed class FakeHealth : IWorkerHealth
    {
        public List<(string Worker, string Reason)> Failures { get; } = [];
        public List<string> Successes { get; } = [];

        public bool IsAvailable(string worker, string? model = null) => true;
        public WorkerHealthStatus GetStatus(string worker, string? model = null) => new(worker, true, 0, null, null);
        public bool TryAcquire(string worker, string? model = null) => true;
        public void RecordSuccess(string worker, string? model = null) => Successes.Add(worker);
        public void RecordFailure(string worker, string reason, string? model = null) => Failures.Add((worker, reason));
    }

    private sealed class FakeCritic(CriticReview review) : IDiffCritic
    {
        public List<CriticRequest> Calls { get; } = [];

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Task.FromResult<CriticReview?>(review);
        }
    }
}
