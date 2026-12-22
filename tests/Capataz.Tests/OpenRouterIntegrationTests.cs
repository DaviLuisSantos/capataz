using Capataz.Core;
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

public sealed class OpenRouterIntegrationTests
{
    private sealed class FakeOpenRouterClient : IOpenRouterClient
    {
        public bool IsEnabled { get; set; } = true;
        public string Model { get; set; } = "nvidia/nemotron-3-ultra-550b-a55b:free";
        public Func<string, string?, OpenRouterResponse>? Handler { get; set; }
        public List<(string Prompt, string? Schema, string? Model)> Calls { get; } = [];

        public Task<OpenRouterResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
            Func<string, ValueTask>? onDelta = null)
        {
            Calls.Add((prompt, jsonSchema, model));
            return Task.FromResult(Handler?.Invoke(prompt, jsonSchema)
                ?? new OpenRouterResponse(null, null, 12, null, "no handler", false));
        }
    }

    private static OpenRouterResponse Answer(string content) =>
        new(content, new TokenUsage(400, 0, 0, 32, 0), 120, "google/gemma-4-31b-it:free", null, false);

    private static WorkerCatalog Catalog() => Build.WorkerCatalog(
        new WorkerRegistry(new[] { "dsh", "codex", "claude" }.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n }))),
        Options.Create(new CapatazOptions()), null, null);

    // ---- Router ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Router_with_openrouter_provider_uses_router_model_and_records_zero_cost()
    {
        var openRouter = new FakeOpenRouterClient
        {
            Handler = (_, _) => Answer(
                "{\"question\":false,\"worker\":\"codex\",\"effort\":\"medium\",\"plan\":false,\"confident\":true,\"reason\":\"alteração direta\"}"),
        };
        var router = Build.ClaudeRouter(
            new RouterOptions { Provider = "openrouter", Executable = "missing-claude" },
            Catalog(), openRouterModel: "openrouter/free", openRouter: openRouter);

        var decision = await router.DecideAsync(new RouteRequest("Fix bug in App.cs", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(ClaudeRouter.OpenRouterSource, decision.Source);
        Assert.Equal("codex", decision.Worker);
        Assert.NotNull(decision.Usage);
        Assert.Equal(0m, decision.Usage.CostUsd);
        Assert.Equal(ClaudeRouter.OpenRouterSource, decision.Usage.Provider);
        Assert.Equal("openrouter/free", Assert.Single(openRouter.Calls).Model);
    }

    [Fact]
    public async Task Router_falls_back_to_openrouter_when_the_primary_fails()
    {
        var openRouter = new FakeOpenRouterClient
        {
            Handler = (_, _) => Answer(
                "{\"question\":true,\"worker\":\"dsh\",\"plan\":false,\"confident\":true,\"reason\":\"leitura\"}"),
        };
        var router = Build.ClaudeRouter(
            new RouterOptions { Provider = "claude", Executable = "missing-claude", Fallback = "openrouter" },
            Catalog(), openRouter: openRouter);

        var decision = await router.DecideAsync(new RouteRequest("Explique o sistema", "/repo", ["dsh", "codex"], false), CancellationToken.None);

        Assert.Equal(ClaudeRouter.OpenRouterSource, decision.Source);
        Assert.True(decision.Question);
        Assert.Equal("dsh", decision.Worker);
        Assert.Null(Assert.Single(openRouter.Calls).Model);
    }

    // ---- DiffCritic & RaceTieJudge --------------------------------------------------------------------------

    [Fact]
    public async Task DiffCritic_uses_openrouter_with_the_first_model_family_and_zero_cost()
    {
        var opts = new CapatazOptions
        {
            OpenRouter = new OpenRouterOptions { Enabled = true, CriticModel = "google/gemma-4-31b-it:free" },
            Critic = new CriticOptions { Enabled = true, Provider = "openrouter", FallbackProvider = "codex" },
        };
        Assert.Equal("nvidia", DiffCritic.FamilyOf("openrouter", opts));

        var openRouter = new FakeOpenRouterClient
        {
            Handler = (_, _) => Answer("{\"approved\":true,\"summary\":\"Tudo certo.\",\"findings\":[]}"),
        };
        var critic = Build.DiffCritic(Options.Create(opts), openRouter: openRouter);
        var review = await critic.ReviewAsync(
            new CriticRequest("/repo", "Fix bug", "diff --git a/a.cs b/a.cs\n+x\n", "dsh"), CancellationToken.None);

        Assert.NotNull(review);
        Assert.True(review.Approved);
        Assert.Equal("openrouter", review.Provider);
        Assert.Equal(0m, review.CostUsd);
        Assert.Equal(400, review.Tokens?.InputTokens);
        Assert.Equal("google/gemma-4-31b-it:free", Assert.Single(openRouter.Calls).Model);
    }

    [Fact]
    public async Task RaceTieJudge_picks_openrouter_only_when_enabled()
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

        var disabled = Build.RaceTieJudge(Options.Create(new CapatazOptions()), Runner);
        Assert.Null(await disabled.PickAsync(request, CancellationToken.None));

        var enabled = Build.RaceTieJudge(
            Options.Create(new CapatazOptions { OpenRouter = new OpenRouterOptions { Enabled = true } }), Runner);
        var verdict = await enabled.PickAsync(request, CancellationToken.None);

        Assert.Equal("openrouter", verdict?.Judge);
        Assert.Equal(["openrouter"], seenProviders);
    }

    // ---- RepoMemoryConsolidator -----------------------------------------------------------------------------

    [Fact]
    public async Task RepoMemoryConsolidator_synthesizes_with_openrouter()
    {
        using var dir = new TempDir("capataz-mem-openrouter");
        var paths = new DataPaths(dir.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);

        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var memory = new SqliteRepoMemoryStore(factory);

        // A real repository: a lesson has to cite a file that exists in the commit of the job.
        using var repo = await TempGitRepo.CreateAsync();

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
            new RepairFinished("subtask:main", 1, 1, true, "dsh", null, 0m, 100, null),
            new EventScope("j1", "main"));
        await events.AppendAsync("j1", JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(true, 0, false, []), new EventScope("j1", null));
        await events.AppendAsync("j1", JobEventTypes.JobCompleted,
            new JobCompleted(true, ["main"], []), new EventScope("j1", null));

        var opts = Options.Create(new CapatazOptions
        {
            Memory = new RepoMemoryOptions { Enabled = true, UseOpenRouter = true },
        });
        var openRouter = new FakeOpenRouterClient
        {
            Handler = (_, _) => Answer(
                "{\"negative\":\"Parser lança NullReferenceException com entrada vazia\",\"positive\":\"Validar null antes de parsear\"}"),
        };

        await Build.RepoMemoryConsolidator(events, memory, opts, TimeProvider.System, openRouter: openRouter)
            .ConsolidateAsync("j1", CancellationToken.None);

        var items = await memory.RelevantAsync(ArmStatistics.RepoKey(repo.Path), "Parser null", [], 5, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Contains(items, i => i.Polarity == "negative" && i.Text.Contains("Parser lança NullReferenceException"));
        Assert.Contains(items, i => i.Polarity == "positive" && i.Text.Contains("Validar null antes de parsear"));
        Assert.Single(openRouter.Calls);
    }
}
