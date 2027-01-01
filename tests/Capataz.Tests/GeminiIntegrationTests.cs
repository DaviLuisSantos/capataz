using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class GeminiIntegrationTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeGeminiClient : IGeminiClient
    {
        public bool IsAvailable { get; set; } = true;
        public string DefaultModel { get; set; } = "gemini-4-hydrogen";
        public string RouterModel { get; set; } = "gemini-3.8-flash";
        public string CriticModel { get; set; } = "gemini-4-hydrogen";
        public string ResearchModel { get; set; } = "gemini-3.8-flash";
        public Func<string, string?, string?, bool, GeminiResponse>? Handler { get; set; }
        public List<(string Prompt, string? Schema, string? Model, bool GoogleSearch)> Calls { get; } = [];
        public TimeSpan LastTimeout { get; private set; }
        public IReadOnlyList<string>? LastFailover { get; private set; }

        public Task<GeminiResponse> GenerateAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct,
            string? model = null, bool googleSearch = false, string? thinkingLevel = null,
            IReadOnlyList<string>? failover = null, Func<string, ValueTask>? onDelta = null)
        {
            Calls.Add((prompt, jsonSchema, model, googleSearch));
            LastTimeout = timeout;
            LastFailover = failover;
            return Task.FromResult(Handler?.Invoke(prompt, jsonSchema, model, googleSearch)
                ?? new GeminiResponse(null, null, null, 15, [], "no handler"));
        }
    }

    private sealed class CountingBudget(bool refuseClaude = false) : IBudgetGuard
    {
        public int ClaudeChecks { get; private set; }

        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, worker, null));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct)
        {
            ClaudeChecks++;
            return Task.FromResult(refuseClaude
                ? new BudgetDecision(BudgetAction.Refuse, "claude", "claude budget reached")
                : new BudgetDecision(BudgetAction.Allow, "claude", null));
        }

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) =>
            Task.FromResult(new BudgetStatus("2026-12", 0, null, 0, 0, 40, 0, 150, false, false));
    }

    private sealed class RecordingLead(string name, Func<LeadRequest, LeadResult> handler) : ILead
    {
        public string Name => name;
        public List<LeadRequest> Requests { get; } = [];

        public Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private static WorkerCatalog Catalog(IBudgetGuard? budget = null) => Build.WorkerCatalog(
        new WorkerRegistry(new[] { "dsh", "codex", "claude" }.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
        Options.Create(new CapatazOptions()), null, budget);

    // ---- GeminiClient ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("low", null)]
    [InlineData("high", "{\"type\":\"object\"}")]
    [InlineData(null, null)]
    public async Task GeminiClient_sends_the_thinking_level_only_when_given(string? level, string? schema)
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            body = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var client = Build.GeminiClient(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            new HttpClient(handler), TimeProvider.System, _ => "key");

        await client.GenerateAsync("hi", schema, TimeSpan.FromSeconds(5), CancellationToken.None, thinkingLevel: level);

        using var doc = JsonDocument.Parse(body!);
        var config = doc.RootElement.GetProperty("generationConfig");
        var thinking = config.GetProperty("thinkingConfig");
        // The summaries show that a model that thinks first is alive (see FirstTokenTimeoutSeconds).
        Assert.True(thinking.GetProperty("includeThoughts").GetBoolean());
        Assert.Equal(level, thinking.TryGetProperty("thinkingLevel", out var sent) ? sent.GetString() : null);
        if (schema is not null)
            Assert.True(config.TryGetProperty("responseJsonSchema", out _));
    }

    [Fact]
    public async Task GeminiClient_sends_header_key_schema_google_search_skips_thoughts_and_prices_tokens()
    {
        string? capturedUrl = null;
        string? capturedKeyHeader = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedKeyHeader = req.Headers.TryGetValues("x-goog-api-key", out var vals) ? string.Join(",", vals) : null;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var payload = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new
                    {
                        content = new
                        {
                            parts = new object[]
                            {
                                new { text = "thinking step should be ignored", thought = true },
                                new { text = "{\"ok\":true}" },
                            },
                        },
                        groundingMetadata = new
                        {
                            groundingChunks = new[]
                            {
                                new { web = new { title = "Official Docs", uri = "https://ai.google.dev/docs" } },
                                new { web = new { title = "Duplicate Docs", uri = "https://ai.google.dev/docs" } },
                                new { web = new { title = "API Reference", uri = "https://ai.google.dev/api" } },
                            },
                        },
                    },
                },
                usageMetadata = new
                {
                    promptTokenCount = 1000,
                    cachedContentTokenCount = 400,
                    candidatesTokenCount = 100,
                    thoughtsTokenCount = 100,
                },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        });

        var opts = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true,
                ApiKeyVariable = "MY_GEMINI_KEY",
                Model = "gemini-4-hydrogen",
            },
        });
        var client = Build.GeminiClient(
            opts,
            new HttpClient(handler),
            TimeProvider.System,
            name => name == "MY_GEMINI_KEY" ? "secret-key-123" : null);

        Assert.True(client.IsAvailable);
        var resp = await client.GenerateAsync(
            "Test prompt",
            "{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}}}",
            TimeSpan.FromSeconds(10),
            CancellationToken.None,
            model: "gemini-4-hydrogen",
            googleSearch: true);

        Assert.Null(resp.Error);
        Assert.Equal("{\"ok\":true}", resp.Content);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-hydrogen:streamGenerateContent?alt=sse", capturedUrl);
        Assert.DoesNotContain("secret-key-123", capturedUrl!);
        Assert.Equal("secret-key-123", capturedKeyHeader);

        Assert.NotNull(resp.Tokens);
        Assert.Equal(1000, resp.Tokens.InputTokens);
        Assert.Equal(400, resp.Tokens.CachedInputTokens);
        Assert.Equal(200, resp.Tokens.OutputTokens);
        Assert.Equal(100, resp.Tokens.ReasoningOutputTokens);
        // Cost: (400 * 0.15 + 600 * 1.50 + 200 * 7.50) / 1_000_000 = (60 + 900 + 1500) / 1e6 = 0.002460m
        Assert.Equal(0.002460m, resp.CostUsd);

        Assert.Equal(2, resp.Sources.Count);
        Assert.Equal("https://ai.google.dev/docs", resp.Sources[0].Uri);
        Assert.Equal("https://ai.google.dev/api", resp.Sources[1].Uri);

        using var sent = JsonDocument.Parse(capturedBody!);
        var genCfg = sent.RootElement.GetProperty("generationConfig");
        Assert.Equal("application/json", genCfg.GetProperty("responseMimeType").GetString());
        Assert.Equal(JsonValueKind.Object, genCfg.GetProperty("responseJsonSchema").ValueKind);
        Assert.True(sent.RootElement.GetProperty("tools")[0].TryGetProperty("googleSearch", out _));
    }

    [Fact]
    public async Task GeminiClient_puts_a_streamed_answer_together()
    {
        const string stream = """
            data: {"candidates":[{"content":{"parts":[{"text":"thinking","thought":true}]}}],"usageMetadata":{"promptTokenCount":10}}

            data: {"candidates":[{"content":{"parts":[{"text":"{\"ok\":"}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":2}}

            data: {"candidates":[{"content":{"parts":[{"text":"true}"}]},"finishReason":"STOP","groundingMetadata":{"groundingChunks":[{"web":{"title":"Docs","uri":"https://ai.google.dev/docs"}}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":5,"thoughtsTokenCount":3}}

            """;
        var client = Build.GeminiClient(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
            }))),
            TimeProvider.System, _ => "key");

        var resp = await client.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(resp.Error);
        Assert.Equal("{\"ok\":true}", resp.Content);
        Assert.Equal(new TokenUsage(10, 0, 0, 8, 3), resp.Tokens);
        Assert.Equal("https://ai.google.dev/docs", Assert.Single(resp.Sources).Uri);
    }

    [Fact]
    public async Task GeminiClient_returns_errors_gracefully_without_throwing()
    {
        var disabledClient = Build.GeminiClient(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = false } }),
            new HttpClient(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("should not send"))),
            environment: _ => "secret");
        Assert.False(disabledClient.IsAvailable);
        var disabledResp = await disabledClient.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("not enabled", disabledResp.Error);

        var enabledOpts = Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } });
        var noKeyClient = Build.GeminiClient(
            enabledOpts,
            new HttpClient(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("should not send"))),
            environment: _ => null);
        Assert.False(noKeyClient.IsAvailable);
        var noKeyResp = await noKeyClient.GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("GEMINI_API_KEY", noKeyResp.Error);

        var httpErrHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"API key not valid\"}}", Encoding.UTF8, "application/json"),
            }));
        var httpErrResp = await Build.GeminiClient(enabledOpts, new HttpClient(httpErrHandler), environment: _ => "bad")
            .GenerateAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Null(httpErrResp.Content);
        Assert.Contains("401", httpErrResp.Error);
        Assert.Contains("API key not valid", httpErrResp.Error);
    }

    [Fact]
    public async Task GeminiWorker_http_error_is_classified_as_rate_limit_and_network_error_as_transient()
    {
        var opts = Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } });
        var dir = Path.GetTempPath();

        var tooMany = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{\"error\":{\"message\":\"slow down\"}}", Encoding.UTF8, "application/json"),
            })));
        var limited = await new GeminiWorker(opts, tooMany, environment: _ => "key")
            .RunAsync(dir, "hi", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask, CancellationToken.None);
        Assert.Contains("Gemini API HTTP 429", limited.FailureReason);
        Assert.Equal(FailureClass.RateLimited, FailureClassifier.Classify(limited.FailureReason).Class);
        Assert.Equal(FailureClass.RateLimited, FailureClassifier.Classify("worker_denied: " + limited.FailureReason).Class);

        var down = new HttpClient(new StubHttpMessageHandler((_, _) => throw new HttpRequestException("name resolution failed")));
        var network = await new GeminiWorker(opts, down, environment: _ => "key")
            .RunAsync(dir, "hi", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask, CancellationToken.None);
        Assert.StartsWith("Gemini worker error:", network.FailureReason);
        Assert.False(network.Cancelled);
        Assert.Equal(FailureClass.TransientInfra, FailureClassifier.Classify(network.FailureReason).Class);
    }

    [Fact]
    public async Task GeminiWorker_gives_every_call_an_id_and_ends_it_after_the_tool_ran_without_touching_the_stuck_detector()
    {
        using var dir = new TempDir("capataz-gemini-calls");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "a.txt"), "x");
        var opts = Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } });
        var step = 0;
        var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var json = step++ == 0
                ? """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"read_file","args":{"path":"a.txt"}}},{"functionCall":{"name":"read_file","args":{"path":"missing.txt"}}}]}}]}"""
                : """{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }));
        var lines = new List<string>();

        var result = await new GeminiWorker(opts, http, environment: _ => "key")
            .RunAsync(dir.Path, "go", TimeSpan.FromSeconds(10), l => { lines.Add(l.Text); return ValueTask.CompletedTask; }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var docs = lines.Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var starts = docs.Where(d => d.GetProperty("type").GetString() == "tool_call").ToList();
        var ends = docs.Where(d => d.GetProperty("type").GetString() == "tool_call_update").ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal(2, ends.Count);
        Assert.NotEqual(starts[0].GetProperty("callId").GetString(), starts[1].GetProperty("callId").GetString());
        Assert.Equal(starts[0].GetProperty("callId").GetString(), ends[0].GetProperty("callId").GetString());
        Assert.Equal("completed", ends[0].GetProperty("status").GetString());
        Assert.Equal("failed", ends[1].GetProperty("status").GetString());
        // The end lines are not tool calls for the activity parser, so the stuck detector sees what it saw before.
        var parser = new WorkerActivityParser();
        Assert.Equal(2, lines.Count(l => parser.Feed(l) is not null));
    }

    [Theory]
    [InlineData("exit=0\nok", "completed", 0, null)]
    [InlineData("exit=2\nboom", "failed", 2, "exit 2")]
    [InlineData("Tool error: nope\nmore", "failed", null, "Tool error: nope")]
    [InlineData("1: line", "completed", null, null)]
    public void EndLine_reads_the_outcome_from_the_tool_text(string result, string status, int? exit, string? error)
    {
        var root = JsonDocument.Parse(GeminiWorker.EndLine("g0-0", result)).RootElement;

        Assert.Equal("tool_call_update", root.GetProperty("type").GetString());
        Assert.Equal("g0-0", root.GetProperty("callId").GetString());
        Assert.Equal(status, root.GetProperty("status").GetString());
        Assert.Equal(exit, root.GetProperty("exitCode").ValueKind == JsonValueKind.Null ? null : root.GetProperty("exitCode").GetInt32());
        Assert.Equal(error, root.GetProperty("error").GetString());
    }

    // ---- GeminiLead, ModelPolicy & Stats -------------------------------------------------------------------

    [Theory]
    [InlineData(true, "openrouter", 60, 60)]
    [InlineData(true, null, 60, 300)] // nobody to hand the plan to: waiting is all that is left
    [InlineData(false, "openrouter", 60, 300)]
    [InlineData(true, "openrouter", 0, 300)]
    public async Task GeminiLead_waits_little_for_free_models_when_there_is_a_fallback(
        bool freeOnly, string? fallback, int freeTimeout, int expected)
    {
        var gemini = new FakeGeminiClient();
        var options = new CapatazOptions();
        options.Gemini.FreeTierOnly = freeOnly;
        options.Lead.Fallback = fallback;
        options.Lead.TimeoutSeconds = 300;
        options.Lead.GeminiFreeTimeoutSeconds = freeTimeout;

        await new GeminiLead(gemini, Options.Create(options)).PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null), CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(expected), gemini.LastTimeout);
    }

    [Theory]
    [InlineData("trivial", true)]
    [InlineData("simple", true)]
    [InlineData("moderate", false)]
    [InlineData("complex", false)]
    [InlineData(null, false)]
    public async Task GeminiLead_lets_the_light_model_plan_only_simple_tasks(string? complexity, bool light)
    {
        var gemini = new FakeGeminiClient
        {
            RouterModel = "gemini-3.5-flash-lite",
            Handler = (_, _, _, _) => new GeminiResponse(null, null, null, 5, [], "gemini free quota blocked: daily", RateLimited: true),
        };
        var options = new CapatazOptions();
        options.Gemini.FreeTierOnly = true;
        options.Lead.Fallback = "openrouter";
        options.OpenRouter.Models = ["vendor/paid"];

        var result = await new GeminiLead(gemini, Options.Create(options)).PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null, Model: "gemini-3.8-flash", Complexity: complexity),
            CancellationToken.None);

        // Without the main model, a harder task goes to the next full models.
        Assert.Equal(light ? ["gemini-3.5-flash-lite"] : ["gemini-3.6-flash"], gemini.LastFailover);
        Assert.Equal(light ? ["gemini-3.8-flash"] : ["gemini-4-hydrogen", "gemini-3.8-flash"], gemini.Calls.Select(c => c.Model).Distinct());
        Assert.Equal(!light, result.ModelOnly);

        // Before a reserve that is free too, and slower, the light model tries as well.
        options.OpenRouter.Models = ["vendor/a:free"];
        await new GeminiLead(gemini, Options.Create(options)).PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null, Model: "gemini-3.8-flash", Complexity: complexity),
            CancellationToken.None);
        Assert.Equal(light ? ["gemini-3.5-flash-lite"] : ["gemini-3.6-flash", "gemini-3.5-flash-lite"], gemini.LastFailover);
    }

    [Fact]
    public async Task GeminiLead_asks_the_next_full_model_after_a_503()
    {
        var gemini = new FakeGeminiClient
        {
            RouterModel = "gemini-3.5-flash-lite",
            Handler = (_, _, _, _) => new GeminiResponse(null, null, null, 5, [], "gemini HTTP 503: high demand", ModelUnavailable: true),
        };
        var options = new CapatazOptions();
        options.Gemini.FreeTierOnly = true;
        options.Lead.Fallback = "openrouter";
        options.OpenRouter.Models = ["vendor/paid"];

        await new GeminiLead(gemini, Options.Create(options)).PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null, Complexity: "complex"), CancellationToken.None);

        Assert.Equal(["gemini-4-hydrogen", "gemini-3.8-flash"], gemini.Calls.Select(c => c.Model));
    }

    [Fact]
    public async Task GeminiLead_keeps_its_own_failover_when_the_reserve_lead_is_disabled()
    {
        // Lead:Fallback = codex with codex turned off: no reserve will plan, so Gemini must not give up its light model.
        var gemini = new FakeGeminiClient();
        var options = new CapatazOptions();
        options.Gemini.FreeTierOnly = true;
        options.Lead.Fallback = "codex";
        options.Lead.TimeoutSeconds = 300;
        options.Lead.GeminiFreeTimeoutSeconds = 60;

        await new GeminiLead(gemini, Options.Create(options), reserve: _ => null).PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["opencode"], null, null, Complexity: "complex"), CancellationToken.None);

        Assert.Null(gemini.LastFailover);
        Assert.Equal(TimeSpan.FromSeconds(300), gemini.LastTimeout);
    }

    [Fact]
    public async Task GeminiLead_reports_the_model_that_answered()
    {
        var gemini = new FakeGeminiClient
        {
            Handler = (_, _, _, _) => new GeminiResponse("not a plan", null, null, 5, [], null, Model: "gemini-3.5-flash-lite"),
        };

        var result = await new GeminiLead(gemini, Options.Create(new CapatazOptions())).PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null), CancellationToken.None);

        Assert.Equal("gemini-3.5-flash-lite", result.Usage.Model);
    }

    [Fact]
    public async Task JobRunner_hands_a_plan_over_without_pausing_gemini_when_only_its_model_is_out()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Lead.ReusePlans = false;
        h.Options.Lead.Provider = "gemini";
        h.Options.Lead.Fallback = "openrouter";
        var health = Build.WorkerHealthTracker(Options.Create(h.Options));
        var gemini = new RecordingLead("gemini", _ => new LeadResult(
            null, "gemini HTTP 429: quota exceeded (requests per day)", new LeadUsage(null, 0m, 5, "gemini-4-hydrogen", false, null, "gemini"),
            ModelOnly: true));
        var reserve = new RecordingLead("openrouter", _ =>
            new LeadResult(new Plan([new Subtask("main", "Edit a", "Do a", ["a.txt"], [], "ok", "fake")]),
                null, new LeadUsage(null, 0m, 40, "nvidia/nemotron", false, null, "openrouter")));

        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });
        var options = Options.Create(h.Options);
        var runner = Build.JobRunner(
            gemini, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, h.Guard,
            fallbackLead: reserve, health: health);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        Assert.Single(gemini.Requests);
        Assert.Single(reserve.Requests);
        Assert.True(health.IsAvailable("gemini"));
    }

    // A free key answers 429 to every request with the search on, so no plan ever came from this lead (2026-12-24).
    [Fact]
    public async Task GeminiLead_plans_without_the_search_when_a_free_key_is_refused_with_it()
    {
        var gemini = new FakeGeminiClient
        {
            Handler = (_, _, _, search) => search
                ? new GeminiResponse(null, null, null, 15, [], "gemini HTTP 429: quota", RateLimited: true)
                : new GeminiResponse(
                    "{\"summary\":\"ok\",\"atomic\":true,\"subtasks\":[{\"id\":\"s1\",\"title\":\"Edit\",\"description\":\"Do x\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"passes\",\"worker\":\"codex\"}]}",
                    null, 0m, 250, [], null),
        };
        var options = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, FreeTierOnly = true },
            Lead = new LeadOptions { Provider = "gemini", GeminiGoogleSearch = true },
        });

        var result = await new GeminiLead(gemini, options)
            .PlanAsync(new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null), CancellationToken.None);

        Assert.NotNull(result.Plan);
        Assert.Equal([true, false], gemini.Calls.Select(c => c.GoogleSearch));
    }

    [Fact]
    public async Task GeminiLead_plans_valid_json_and_reports_unavailable_without_key()
    {
        var opts = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, Model = "gemini-4-hydrogen" },
            Lead = new LeadOptions { Provider = "gemini", GeminiGoogleSearch = true },
        });
        var gemini = new FakeGeminiClient
        {
            Handler = (_, _, model, search) =>
            {
                Assert.Equal("gemini-4-hydrogen", model);
                Assert.True(search);
                return new GeminiResponse(
                    "{\"summary\":\"ok\",\"atomic\":true,\"subtasks\":[{\"id\":\"s1\",\"title\":\"Edit\",\"description\":\"Do x\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"passes\",\"worker\":\"codex\",\"verifyAlone\":true,\"decisions\":[]}]}",
                    new TokenUsage(800, 0, 0, 120, 0),
                    0.0021m,
                    250,
                    [],
                    null);
            },
        };

        var lead = new GeminiLead(gemini, opts);
        var res = await lead.PlanAsync(new LeadRequest("/repo", "Edit a.cs", ["codex", "claude"], "dotnet test", null), CancellationToken.None);

        Assert.Null(res.Error);
        Assert.NotNull(res.Plan);
        Assert.Single(res.Plan.Subtasks);
        Assert.Equal("gemini", res.Usage.Provider);
        Assert.Equal("gemini-4-hydrogen", res.Usage.Model);
        Assert.Equal(0.0021m, res.Usage.CostUsd);

        var unavailableLead = new GeminiLead(new FakeGeminiClient { IsAvailable = false }, opts);
        var missing = await unavailableLead.PlanAsync(
            new LeadRequest("/repo", "Edit a.cs", ["codex"], null, null), CancellationToken.None);
        Assert.Null(missing.Plan);
        Assert.Contains("not available", missing.Error);
    }

    [Fact]
    public async Task ModelPolicy_and_StatsService_treat_gemini_lead_as_non_claude_money_provider()
    {
        var opts = new CapatazOptions
        {
            Lead = new LeadOptions
            {
                Provider = "gemini",
                Model = "sonnet",
                EscalationProvider = "claude",
                EscalatePriorFailure = true,
            },
        };
        var budget = new CountingBudget();
        var policy = Build.ModelPolicy(options: Options.Create(opts), budget: budget);

        var attempt1 = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j1", null, 1, 0, "gemini", null, null, ["codex"], false, RouteReasons.Plan),
            CancellationToken.None);
        Assert.Equal(("gemini", null, RouteReasons.Plan), (attempt1.Route.Worker, attempt1.Route.Model, attempt1.Route.Reason));
        Assert.Equal(0, budget.ClaudeChecks);

        var attempt2 = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Lead, "j1", null, 2, 0, "gemini", null, null, ["codex"], false, RouteReasons.Plan),
            CancellationToken.None);
        Assert.Equal(("claude", "sonnet", RouteReasons.EscalationProvider),
            (attempt2.Route.Worker, attempt2.Route.Model, attempt2.Route.Reason));
        Assert.Equal(1, budget.ClaudeChecks);

        await using var h = await CoreHarness.CreateAsync();
        var usage = new LeadUsage(new TokenUsage(500, 0, 0, 100, 0), 0.0015m, 200, "gemini-4-hydrogen", false, null, "gemini");
        await h.Store.AppendAsync(
            "j1",
            JobEventTypes.PlanCreated,
            new PlanCreated(1, new Plan([new Subtask("s1", "T", "D", ["a.cs"], [], "ok", "codex")]), [], [usage]),
            new EventScope("j1", null));

        var report = await new StatsService(h.Store, Options.Create(opts))
            .GetAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var geminiStats = Assert.Single(report.ByWorker, w => w.Worker == "gemini-lead");
        Assert.True(geminiStats.Paid);
        Assert.Equal(0.0015m, geminiStats.Totals.Cost.MoneyUsd);
        var status = await h.Guard.GetStatusAsync(null, CancellationToken.None);
        Assert.Equal(0, status.ClaudeCallsToday);
    }

    // ---- ClaudeRouter, DiffCritic & RaceTieJudge -----------------------------------------------------------

    [Fact]
    public async Task Router_supports_gemini_as_primary_and_as_fallback_with_cost_recorded()
    {
        var budget = new CountingBudget(refuseClaude: true);
        var gemini = new FakeGeminiClient
        {
            Handler = (_, _, model, search) =>
            {
                Assert.Equal("gemini-3.8-flash", model);
                Assert.False(search);
                return new GeminiResponse(
                    "{\"question\":false,\"worker\":\"codex\",\"effort\":\"medium\",\"plan\":false,\"confident\":true,\"reason\":\"small fix\"}",
                    new TokenUsage(300, 0, 0, 25, 0),
                    0.000319m,
                    110,
                    [],
                    null);
            },
        };

        var primaryRouter = Build.ClaudeRouter(
            new RouterOptions { Provider = "gemini", Executable = "missing-claude" },
            Catalog(budget), budget, gemini: gemini);
        var decision1 = await primaryRouter.DecideAsync(
            new RouteRequest("Fix typo", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(0, budget.ClaudeChecks);
        Assert.Equal(ClaudeRouter.GeminiSource, decision1.Source);
        Assert.Equal("codex", decision1.Worker);
        Assert.Equal(0.000319m, decision1.Usage?.CostUsd);
        Assert.Equal("gemini", decision1.Usage?.Provider);

        var fallbackRouter = Build.ClaudeRouter(
            new RouterOptions { Provider = "claude", Fallback = "gemini" },
            Catalog(budget), budget, gemini: gemini);
        var decision2 = await fallbackRouter.DecideAsync(
            new RouteRequest("Fix typo", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(1, budget.ClaudeChecks);
        Assert.Equal(ClaudeRouter.GeminiSource, decision2.Source);
        Assert.Equal(0.000319m, decision2.Usage?.CostUsd);
    }

    [Fact]
    public async Task DiffCritic_uses_gemini_with_google_family_and_falls_back_when_unavailable()
    {
        var opts = new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, Model = "gemini-4-hydrogen" },
            Critic = new CriticOptions { Enabled = true, Provider = "gemini", FallbackProvider = "codex" },
        };
        Assert.Equal("google", DiffCritic.FamilyOf("gemini", opts));

        var gemini = new FakeGeminiClient
        {
            Handler = (_, _, model, search) =>
            {
                Assert.Equal("gemini-4-hydrogen", model);
                Assert.False(search);
                return new GeminiResponse(
                    "{\"approved\":false,\"summary\":\"Bug found.\",\"findings\":[{\"severity\":\"blocking\",\"file\":\"a.cs\",\"message\":\"NPE\"}]}",
                    new TokenUsage(600, 0, 0, 50, 0),
                    0.001275m,
                    190,
                    [],
                    null);
            },
        };

        var critic = Build.DiffCritic(Options.Create(opts), gemini: gemini);
        var review = await critic.ReviewAsync(
            new CriticRequest("/repo", "Fix bug", "diff --git a/a.cs b/a.cs\n+x\n", "codex"), CancellationToken.None);

        Assert.NotNull(review);
        Assert.False(review.Approved);
        Assert.Equal("gemini", review.Provider);
        Assert.Equal(0.001275m, review.CostUsd);
        Assert.Equal(600, review.Tokens?.InputTokens);

        // When Gemini is unavailable and fallback executable is also missing, critic skips cleanly (returns null).
        var unavailableCritic = Build.DiffCritic(
            Options.Create(new CapatazOptions
            {
                Gemini = new GeminiOptions { Enabled = true },
                Critic = new CriticOptions { Enabled = true, Provider = "gemini", FallbackProvider = "missing-cli" },
            }),
            gemini: new FakeGeminiClient { IsAvailable = false });
        Assert.Null(await unavailableCritic.ReviewAsync(
            new CriticRequest("/repo", "Fix bug", "diff --git a/a.cs b/a.cs\n+x\n", "codex"), CancellationToken.None));
    }

    [Fact]
    public async Task RaceTieJudge_picks_gemini_when_enabled_and_excludes_when_disabled()
    {
        var seenProviders = new List<string>();
        Task<string?> Runner(string provider, string repo, string prompt, string schema, CancellationToken ct)
        {
            seenProviders.Add(provider);
            return Task.FromResult<string?>("{\"winner\":\"A\",\"reason\":\"handles edge case\"}");
        }

        var request = new RaceTieRequest(
            "/repo", "Fix",
            [new("c1", "codex", "D1"), new("c2", "claude", "D2"), new("c3", "dsh", "D3")],
            ["codex", "claude", "dsh"]);

        var disabled = Build.RaceTieJudge(Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = false } }), Runner);
        Assert.Null(await disabled.PickAsync(request, CancellationToken.None));
        Assert.Empty(seenProviders);

        var enabled = Build.RaceTieJudge(Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }), Runner);
        var verdict = await enabled.PickAsync(request, CancellationToken.None);

        Assert.NotNull(verdict);
        Assert.Equal("gemini", verdict.Judge);
        Assert.Equal("c1", verdict.WinnerId);
        Assert.Equal(["gemini"], seenProviders);
    }

    // ---- WebResearcher & JobRunner fallback -----------------------------------------------------------------

    [Fact]
    public async Task GeminiWebResearcher_triggers_on_external_cues_skips_internal_refactors_and_keeps_stable_prefix()
    {
        Assert.True(GeminiWebResearcher.NeedsExternalResearch("Search the web for the Gemini generateContent docs"));
        Assert.True(GeminiWebResearcher.NeedsExternalResearch("Check https://example.com/spec and add webhook header"));
        Assert.False(GeminiWebResearcher.NeedsExternalResearch("Rename private helper ParseTokens inside JsonHelper.cs"));

        var gemini = new FakeGeminiClient
        {
            Handler = (_, schema, model, search) =>
            {
                Assert.Null(schema);
                Assert.Equal("gemini-3.8-flash", model);
                Assert.True(search);
                return new GeminiResponse(
                    "- Use x-goog-api-key header.",
                    new TokenUsage(100, 0, 0, 20, 0),
                    0.00015m,
                    80,
                    [new GeminiGroundingSource("Gemini REST Docs", "https://ai.google.dev/api")],
                    null);
            },
        };
        var opts = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, ResearchModel = "gemini-3.8-flash" },
            Lead = new LeadOptions { WebResearch = true, WebResearchMaxChars = 2000 },
        });
        var researcher = new GeminiWebResearcher(gemini, opts);

        Assert.Null(await researcher.ResearchAsync("Rename private method Foo to Bar in Worker.cs", CancellationToken.None));
        Assert.Empty(gemini.Calls);

        var notes = await researcher.ResearchAsync("Look up the Google Gemini SDK authentication header and update it", CancellationToken.None);
        Assert.NotNull(notes);
        Assert.Contains("External web research", notes);
        Assert.Contains("x-goog-api-key", notes);
        Assert.Contains("https://ai.google.dev/api", notes);
        Assert.Single(gemini.Calls);

        var reqWithout = new LeadRequest("/repo", "Job", ["codex"], null, null, RepoMap: "a.cs");
        var reqWith = reqWithout with { WebResearch = notes };
        Assert.Equal(LeadPrompt.StablePrefix(reqWithout), LeadPrompt.StablePrefix(reqWith));
        Assert.Contains("External web research", LeadPrompt.JobPart(reqWith));
    }

    [Theory]
    [InlineData("Adicione um endpoint na API do ASP.NET que lê do SQLite", false)]
    [InlineData("Atualize o pacote react para a versão nova", false)]
    [InlineData("Pesquise como o SDK novo do Stripe faz webhooks e implemente", true)]
    [InlineData("Siga https://example.com/guia para configurar", true)]
    public void Research_is_needed_only_when_asked(string prompt, bool expected) =>
        Assert.Equal(expected, GeminiWebResearcher.NeedsExternalResearch(prompt));

    [Fact]
    public async Task Research_is_skipped_when_google_search_is_off()
    {
        var gemini = new FakeGeminiClient();
        var opts = Options.Create(new CapatazOptions
        {
            Lead = new LeadOptions { WebResearch = true, GeminiGoogleSearch = false },
        });

        Assert.Null(await new GeminiWebResearcher(gemini, opts).ResearchAsync("Pesquise a API nova", CancellationToken.None));
        Assert.Empty(gemini.Calls);
    }

    private sealed class FoundResearch : IWebResearcher
    {
        public Task<string?> ResearchAsync(string prompt, CancellationToken ct) => Task.FromResult<string?>("notes");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("document", true)]
    public async Task JobRunner_falls_back_to_codex_when_gemini_lead_is_unavailable(string? kind, bool? researchRecorded)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Options.Gemini.Enabled = true;
        h.Options.Lead.ReusePlans = false;
        h.Options.Lead.Provider = "gemini";
        h.Options.Lead.Fallback = "codex";
        h.Options.Lead.WebResearch = true;

        var unavailableGeminiLead = new GeminiLead(
            Build.GeminiClient(Options.Create(h.Options), environment: _ => null),
            Options.Create(h.Options));
        var fallbackCodexLead = new RecordingLead("codex", _ =>
            new LeadResult(new Plan([new Subtask("main", "Edit a", "Do a", ["a.txt"], [], "ok", "fake")]),
                null, new LeadUsage(null, 0m, 40, "gpt-6-luna", false, null, "codex")));

        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true, Kind = kind });
        var options = Options.Create(h.Options);
        var runner = Build.JobRunner(
            unavailableGeminiLead, h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, h.Guard,
            fallbackLead: fallbackCodexLead, webResearcher: new FoundResearch());

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var events = await h.Store.ReadJobAsync(jobId);
        Assert.Equal(JobStatus.Planned, JobProjection.Fold(events, DateTimeOffset.UtcNow).Status);
        Assert.Single(fallbackCodexLead.Requests);
        // The factual audit has to know that a source was used and not kept.
        Assert.Equal(researchRecorded, Assert.Single(events, e => e.Type == JobEventTypes.PlanCreated).GetPayload<PlanCreated>().WebResearch);
    }
}
