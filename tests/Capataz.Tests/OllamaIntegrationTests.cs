using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class OllamaIntegrationTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeOllamaClient : IOllamaClient
    {
        public bool IsEnabled { get; set; } = true;
        public string Model { get; set; } = "qwen3:8b";
        public Func<string, string?, OllamaResponse>? Handler { get; set; }
        public List<(string Prompt, string? Schema, bool? Think)> Calls { get; } = [];

        public Task<OllamaResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null)
        {
            Calls.Add((prompt, jsonSchema, think));
            return Task.FromResult(Handler?.Invoke(prompt, jsonSchema)
                ?? new OllamaResponse(null, null, 12, "no handler"));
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

    private static WorkerCatalog Catalog(IBudgetGuard? budget = null) => Build.WorkerCatalog(
        new WorkerRegistry(new[] { "dsh", "codex", "claude" }.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
        Options.Create(new CapatazOptions()), null, budget);

    // ---- OllamaClient ---------------------------------------------------------------------------------------

    [Fact]
    public async Task OllamaClient_sends_json_schema_object_strips_think_tags_and_reads_tokens()
    {
        string? capturedBody = null;
        string? capturedUrl = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var json = JsonSerializer.Serialize(new
            {
                message = new { role = "assistant", content = "<think>internal thoughts</think>\n{\"question\":true}" },
                prompt_eval_count = 123,
                eval_count = 45,
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var client = Build.OllamaClient(
            Options.Create(new CapatazOptions { Ollama = new OllamaOptions { Enabled = true, Model = "qwen3:8b" } }),
            new HttpClient(handler));

        var resp = await client.ChatAsync("classify", "{\"type\":\"object\",\"properties\":{\"question\":{\"type\":\"boolean\"}}}",
            TimeSpan.FromSeconds(10), CancellationToken.None, think: false);

        Assert.Null(resp.Error);
        Assert.Equal("{\"question\":true}", resp.Content);
        Assert.NotNull(resp.Tokens);
        Assert.Equal(123, resp.Tokens.InputTokens);
        Assert.Equal(45, resp.Tokens.OutputTokens);
        Assert.Equal("http://127.0.0.1:11434/api/chat", capturedUrl);

        using var sent = JsonDocument.Parse(capturedBody!);
        Assert.Equal("qwen3:8b", sent.RootElement.GetProperty("model").GetString());
        Assert.False(sent.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(sent.RootElement.GetProperty("think").GetBoolean());
        Assert.Equal("5m", sent.RootElement.GetProperty("keep_alive").GetString());
        Assert.Equal(24576, sent.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
        // Must be serialized as a JSON Schema object, not an escaped string.
        Assert.Equal(JsonValueKind.Object, sent.RootElement.GetProperty("format").ValueKind);
    }

    [Fact]
    public async Task OllamaClient_returns_error_without_throwing_on_http_failure_or_timeout()
    {
        var errorHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("server error"),
            }));
        var opts = Options.Create(new CapatazOptions { Ollama = new OllamaOptions { Enabled = true } });

        var httpFail = await Build.OllamaClient(opts, new HttpClient(errorHandler))
            .ChatAsync("hi", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(httpFail.Content);
        Assert.Contains("500", httpFail.Error);

        var slowHandler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var timedOut = await Build.OllamaClient(opts, new HttpClient(slowHandler))
            .ChatAsync("hi", null, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Null(timedOut.Content);
        Assert.Contains("timed out", timedOut.Error);
    }

    // ---- Router ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Router_with_ollama_provider_skips_claude_budget_and_records_zero_cost()
    {
        var budget = new CountingBudget();
        var ollama = new FakeOllamaClient
        {
            Handler = (_, _) => new OllamaResponse(
                "{\"question\":false,\"worker\":\"codex\",\"effort\":\"medium\",\"plan\":false,\"confident\":true,\"reason\":\"alteração direta\"}",
                new TokenUsage(400, 0, 0, 32, 0),
                180,
                null),
        };
        var router = Build.ClaudeRouter(
            new RouterOptions { Provider = "ollama", Executable = "missing-claude" },
            Catalog(budget), budget, ollama: ollama);

        var decision = await router.DecideAsync(new RouteRequest("Fix bug in App.cs", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(0, budget.ClaudeChecks);
        Assert.Equal(ClaudeRouter.OllamaSource, decision.Source);
        Assert.Equal("codex", decision.Worker);
        Assert.False(decision.Question);
        Assert.NotNull(decision.Usage);
        Assert.Equal(0m, decision.Usage.CostUsd);
        Assert.Equal(ClaudeRouter.OllamaSource, decision.Usage.Provider);
        Assert.False(Assert.Single(ollama.Calls).Think);
    }

    [Fact]
    public async Task Router_falls_back_from_claude_to_ollama_when_claude_budget_refuses()
    {
        var budget = new CountingBudget(refuseClaude: true);
        var ollama = new FakeOllamaClient
        {
            Handler = (_, _) => new OllamaResponse(
                "{\"question\":true,\"worker\":\"dsh\",\"plan\":false,\"confident\":true,\"reason\":\"leitura\"}",
                new TokenUsage(200, 0, 0, 20, 0),
                90,
                null),
        };
        var router = Build.ClaudeRouter(
            new RouterOptions { Provider = "claude", Fallback = "ollama" },
            Catalog(budget), budget, ollama: ollama);

        var decision = await router.DecideAsync(new RouteRequest("Explique o sistema", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(1, budget.ClaudeChecks);
        Assert.Equal(ClaudeRouter.OllamaSource, decision.Source);
        Assert.True(decision.Question);
        Assert.Equal("dsh", decision.Worker);
    }

    [Fact]
    public async Task Router_with_ollama_provider_falls_back_to_rules_when_ollama_fails()
    {
        var ollama = new FakeOllamaClient { Handler = (_, _) => new OllamaResponse(null, null, 10, "connection refused") };
        var router = Build.ClaudeRouter(
            new RouterOptions { Provider = "ollama" },
            Catalog(), ollama: ollama);

        var decision = await router.DecideAsync(new RouteRequest("Fix x", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(RuleRouter.Source, decision.Source);
        Assert.False(decision.Question);
        Assert.Contains("connection refused", decision.Reason);
    }

    // ---- DiffCritic & RaceTieJudge --------------------------------------------------------------------------

    [Fact]
    public async Task DiffCritic_uses_ollama_with_qwen_family_and_zero_cost()
    {
        var opts = new CapatazOptions
        {
            Ollama = new OllamaOptions { Enabled = true, Model = "qwen3:8b" },
            Critic = new CriticOptions { Enabled = true, Provider = "ollama", FallbackProvider = "codex" },
        };
        Assert.Equal("qwen", DiffCritic.FamilyOf("ollama", opts));

        var ollama = new FakeOllamaClient
        {
            Handler = (_, _) => new OllamaResponse(
                "{\"approved\":true,\"summary\":\"Tudo certo.\",\"findings\":[]}",
                new TokenUsage(500, 0, 0, 40, 0),
                210,
                null),
        };
        var critic = Build.DiffCritic(Options.Create(opts), ollama: ollama);
        var review = await critic.ReviewAsync(
            new CriticRequest("/repo", "Fix bug", "diff --git a/a.cs b/a.cs\n+x\n", "dsh"), CancellationToken.None);

        Assert.NotNull(review);
        Assert.True(review.Approved);
        Assert.Equal("ollama", review.Provider);
        Assert.Equal(0m, review.CostUsd);
        Assert.Equal(500, review.Tokens?.InputTokens);
    }

    [Fact]
    public async Task RaceTieJudge_picks_ollama_as_fourth_family_when_enabled()
    {
        var seenProviders = new List<string>();
        Task<string?> Runner(string provider, string repo, string prompt, string schema, CancellationToken ct)
        {
            seenProviders.Add(provider);
            return Task.FromResult<string?>("{\"winner\":\"B\",\"reason\":\"cleaner\"}");
        }

        var request = new RaceTieRequest(
            "/repo", "Fix",
            [new("c1", "codex", "D1"), new("c2", "claude", "D2"), new("c3", "dsh", "D3")],
            ["codex", "claude", "dsh"]);

        var disabled = Build.RaceTieJudge(Options.Create(new CapatazOptions { Ollama = new OllamaOptions { Enabled = false } }), Runner);
        Assert.Null(await disabled.PickAsync(request, CancellationToken.None));
        Assert.Empty(seenProviders);

        var enabled = Build.RaceTieJudge(Options.Create(new CapatazOptions { Ollama = new OllamaOptions { Enabled = true } }), Runner);
        var verdict = await enabled.PickAsync(request, CancellationToken.None);

        Assert.NotNull(verdict);
        Assert.Equal("ollama", verdict.Judge);
        Assert.Equal("c2", verdict.WinnerId);
        Assert.Equal(["ollama"], seenProviders);
    }

    // ---- RepoMemoryConsolidator -----------------------------------------------------------------------------

    [Fact]
    public async Task RepoMemoryConsolidator_synthesizes_with_ollama_and_falls_back_on_error()
    {
        using var dir = new TempDir("capataz-mem-ollama");
        var paths = new DataPaths(dir.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);

        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var memory = new SqliteRepoMemoryStore(factory);

        // Real repositories: a lesson has to cite a file that exists in the commit of the job.
        using var repo = await TempGitRepo.CreateAsync();
        using var repo2 = await TempGitRepo.CreateAsync();

        await events.AppendAsync("j1", JobEventTypes.JobCreated,
            new JobCreated(repo.Path, "Fix null check", "dotnet test", null, ["dsh"], "HEAD", repo.InitialCommit, false),
            new EventScope("j1", null));
        await events.AppendAsync("j1", JobEventTypes.SubtaskScheduled,
            new SubtaskScheduled("main", "task-main", "dsh", "br-main", []), new EventScope("j1", "main"));
        await events.AppendAsync("j1", EventTypes.ChangesCommitted,
            new ChangesCommitted(repo.InitialCommit, ["README.md"]), new EventScope("j1", "main"));
        await events.AppendAsync("j1", JobEventTypes.RepairStarted,
            new RepairStarted("subtask:main", 1, 1, "dsh", "test_failed"), new EventScope("j1", "main"));
        await events.AppendAsync("j1", JobEventTypes.RepairFinished,
            new RepairFinished("subtask:main", 1, 1, false, "dsh", null, 0m, 100, "NullReferenceException in Parser"),
            new EventScope("j1", "main"));
        await events.AppendAsync("j1", JobEventTypes.RepairStarted,
            new RepairStarted("subtask:main", 2, 1, "claude", "test_failed"), new EventScope("j1", "main"));
        await events.AppendAsync("j1", JobEventTypes.RepairFinished,
            new RepairFinished("subtask:main", 2, 1, true, "claude", null, 0.1m, 120, null),
            new EventScope("j1", "main"));
        await events.AppendAsync("j1", JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(true, 0, false, []), new EventScope("j1", null));
        await events.AppendAsync("j1", JobEventTypes.JobCompleted,
            new JobCompleted(true, ["main"], []), new EventScope("j1", null));

        var opts = Options.Create(new CapatazOptions
        {
            Ollama = new OllamaOptions { Enabled = true },
            Memory = new RepoMemoryOptions { Enabled = true, UseOllama = true },
        });
        var ollama = new FakeOllamaClient
        {
            Handler = (_, _) => new OllamaResponse(
                "{\"negative\":\"Parser lança NullReferenceException com entrada vazia\",\"positive\":\"Validar null antes de parsear\"}",
                new TokenUsage(100, 0, 0, 25, 0), 50, null),
        };

        await Build.RepoMemoryConsolidator(events, memory, opts, TimeProvider.System, ollama)
            .ConsolidateAsync("j1", CancellationToken.None);

        var items = await memory.RelevantAsync(ArmStatistics.RepoKey(repo.Path), "Parser null", [], 5, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Contains(items, i => i.Polarity == "negative" && i.Text.Contains("Parser lança NullReferenceException"));
        Assert.Contains(items, i => i.Polarity == "positive" && i.Text.Contains("Validar null antes de parsear"));

        // On Ollama failure, the blocking finding of the critic is still written.
        await events.AppendAsync("j2", JobEventTypes.JobCreated,
            new JobCreated(repo2.Path, "Fix build", "dotnet test", null, ["dsh"], "HEAD", repo2.InitialCommit, false),
            new EventScope("j2", null));
        await events.AppendAsync("j2", JobEventTypes.CriticFinished,
            new CriticFinished(new CriticReview(false, "resumo",
                [new CriticFinding("blocking", "README.md", "falta registrar o parser no container")], "claude", 10)),
            new EventScope("j2", null));
        await events.AppendAsync("j2", JobEventTypes.RepairStarted,
            new RepairStarted("subtask:main", 1, 1, "dsh", "build_failed"), new EventScope("j2", "main"));
        await events.AppendAsync("j2", JobEventTypes.RepairFinished,
            new RepairFinished("subtask:main", 1, 1, true, "dsh", null, 0m, 80, null),
            new EventScope("j2", "main"));
        await events.AppendAsync("j2", JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(true, 0, false, []), new EventScope("j2", null));
        await events.AppendAsync("j2", JobEventTypes.JobCompleted,
            new JobCompleted(true, ["main"], []), new EventScope("j2", null));

        var failingOllama = new FakeOllamaClient { Handler = (_, _) => new OllamaResponse(null, null, 10, "down") };
        await Build.RepoMemoryConsolidator(events, memory, opts, TimeProvider.System, failingOllama)
            .ConsolidateAsync("j2", CancellationToken.None);

        var fallbackItems = await memory.RelevantAsync(ArmStatistics.RepoKey(repo2.Path), "registrar parser", [], 5, DateTimeOffset.UtcNow, CancellationToken.None);
        var fallback = Assert.Single(fallbackItems);
        Assert.Equal("README.md: falta registrar o parser no container", fallback.Text);
        Assert.Equal(("negative", "critic"), (fallback.Polarity, fallback.Origin));
    }
}
