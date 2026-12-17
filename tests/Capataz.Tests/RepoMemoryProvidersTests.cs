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

public sealed class RepoMemoryProvidersTests
{
    private sealed class FakeOllama(string? content) : IOllamaClient
    {
        public bool IsEnabled { get; set; } = true;
        public string Model { get; set; } = "qwen3:8b";
        public int Calls { get; private set; }

        public Task<OllamaResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null, bool? think = null)
        {
            Calls++;
            return Task.FromResult(content is null
                ? new OllamaResponse(null, null, 10, "down")
                : new OllamaResponse(content, new TokenUsage(100, 0, 0, 25, 0), 50, null));
        }
    }

    private sealed class FakeOpenRouter(string? content) : IOpenRouterClient
    {
        public bool IsEnabled { get; set; } = true;
        public string Model { get; set; } = "free";
        public int Calls { get; private set; }

        public Task<OpenRouterResponse> ChatAsync(
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null)
        {
            Calls++;
            return Task.FromResult(content is null
                ? new OpenRouterResponse(null, null, 10, null, "down", false)
                : new OpenRouterResponse(content, new TokenUsage(100, 0, 0, 25, 0), 50, "free", null, false));
        }
    }

    private static string Lessons(string tag) =>
        $"{{\"negative\":\"negativo {tag} Parser null\",\"positive\":\"positivo {tag} Parser null\"}}";

    private static async Task<IReadOnlyList<RepoMemoryItem>> RunAsync(
        TempDir dir, RepoMemoryOptions memoryOptions, IOllamaClient? ollama, IOpenRouterClient? openRouter)
    {
        var paths = new DataPaths(dir.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();

        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var memory = new SqliteRepoMemoryStore(factory);

        await events.AppendAsync("j1", JobEventTypes.JobCreated,
            new JobCreated("/repo/app", "Fix null check", "dotnet test", null, ["dsh"], "HEAD", "abc", false),
            new EventScope("j1", null));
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
        await events.AppendAsync("j1", JobEventTypes.JobCompleted,
            new JobCompleted(true, ["main"], []), new EventScope("j1", null));

        var opts = Options.Create(new CapatazOptions { Memory = memoryOptions });
        await Build.RepoMemoryConsolidator(events, memory, opts, TimeProvider.System, ollama, openRouter)
            .ConsolidateAsync("j1", CancellationToken.None);

        return await memory.RelevantAsync(
            ArmStatistics.RepoKey("/repo/app"), "Parser null", [], 5, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    [Fact]
    public async Task Uses_first_enabled_provider_in_order()
    {
        using var dir = new TempDir("capataz-mem-providers-order");
        var ollama = new FakeOllama(Lessons("ollama"));
        var openRouter = new FakeOpenRouter(Lessons("openrouter"));

        var items = await RunAsync(
            dir, new RepoMemoryOptions { Providers = ["ollama", "openrouter"] }, ollama, openRouter);

        Assert.Equal(1, ollama.Calls);
        Assert.Equal(0, openRouter.Calls);
        Assert.Contains(items, i => i.Polarity == "negative" && i.Text.Contains("negativo ollama"));
        Assert.Contains(items, i => i.Polarity == "positive" && i.Text.Contains("positivo ollama"));
    }

    [Fact]
    public async Task Falls_through_on_error()
    {
        using var dir = new TempDir("capataz-mem-providers-fall");
        var ollama = new FakeOllama(null);
        var openRouter = new FakeOpenRouter(Lessons("openrouter"));

        var items = await RunAsync(
            dir, new RepoMemoryOptions { Providers = ["ollama", "openrouter"] }, ollama, openRouter);

        Assert.Equal(1, ollama.Calls);
        Assert.Equal(1, openRouter.Calls);
        Assert.Contains(items, i => i.Polarity == "negative" && i.Text.Contains("negativo openrouter"));
        Assert.Contains(items, i => i.Polarity == "positive" && i.Text.Contains("positivo openrouter"));
    }

    [Fact]
    public async Task Legacy_flags_keep_openrouter_first()
    {
        var legacy = new RepoMemoryOptions { UseOllama = true, UseOpenRouter = true };
        Assert.Equal(["openrouter", "ollama"], legacy.EffectiveProviders);
        Assert.Equal(["ollama"], new RepoMemoryOptions { UseOllama = true }.EffectiveProviders);
        Assert.Empty(new RepoMemoryOptions().EffectiveProviders);
        Assert.Equal(["ollama"], new RepoMemoryOptions { Providers = ["ollama"], UseOpenRouter = true }.EffectiveProviders);

        using var dir = new TempDir("capataz-mem-providers-legacy");
        var ollama = new FakeOllama(Lessons("ollama"));
        var openRouter = new FakeOpenRouter(Lessons("openrouter"));

        var items = await RunAsync(dir, legacy, ollama, openRouter);

        Assert.Equal(1, openRouter.Calls);
        Assert.Equal(0, ollama.Calls);
        Assert.Contains(items, i => i.Polarity == "negative" && i.Text.Contains("negativo openrouter"));
    }
}
