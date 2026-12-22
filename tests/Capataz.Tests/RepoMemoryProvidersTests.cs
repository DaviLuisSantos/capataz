using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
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
            string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null,
            Func<string, ValueTask>? onDelta = null)
        {
            Calls++;
            return Task.FromResult(content is null
                ? new OpenRouterResponse(null, null, 10, null, "down", false)
                : new OpenRouterResponse(content, new TokenUsage(100, 0, 0, 25, 0), 50, "free", null, false));
        }
    }

    /// <summary>Keeps what the consolidator stores, so these tests do not depend on the rules of the store.</summary>
    private sealed class RecordingMemory : IRepoMemoryStore
    {
        public List<RepoMemoryItem> Items { get; } = [];

        public Task AddAsync(RepoMemoryItem item, CancellationToken ct)
        {
            Items.Add(item);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
            string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RepoMemoryItem>>(Items);
    }

    private static string Lessons(string tag) =>
        $"{{\"negative\":\"negativo {tag} Parser null\",\"positive\":\"positivo {tag} Parser null\"}}";

    /// <summary>A job repaired on the second attempt, on the README of a real repository, that then passed its tests.</summary>
    private static async Task<IReadOnlyList<RepoMemoryItem>> RunAsync(
        TempDir dir, RepoMemoryOptions memoryOptions, IOllamaClient? ollama, IOpenRouterClient? openRouter,
        bool localOnly = false)
    {
        var paths = new DataPaths(dir.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);

        using var repo = await TempGitRepo.CreateAsync();
        if (localOnly)
            memoryOptions.LocalOnlyRepos = [repo.Path];

        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var memory = new RecordingMemory();

        Task Append<T>(string type, T payload, string? subtask = null) =>
            events.AppendAsync("j1", type, payload, new EventScope("j1", subtask));

        await Append(JobEventTypes.JobCreated,
            new JobCreated(repo.Path, "Fix null check", "dotnet test", null, ["dsh"], "HEAD", repo.InitialCommit, false));
        await Append(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("main", "task-main", "dsh", "br-main", []));
        await Append(EventTypes.ChangesCommitted, new ChangesCommitted(repo.InitialCommit, ["README.md"]), "main");
        await Append(JobEventTypes.RepairStarted, new RepairStarted("subtask:main", 1, 1, "dsh", "test_failed"), "main");
        await Append(JobEventTypes.RepairFinished,
            new RepairFinished("subtask:main", 1, 1, false, "dsh", null, 0m, 100, "NullReferenceException in Parser"), "main");
        await Append(JobEventTypes.RepairStarted, new RepairStarted("subtask:main", 2, 1, "claude", "test_failed"), "main");
        await Append(JobEventTypes.RepairFinished,
            new RepairFinished("subtask:main", 2, 1, true, "claude", null, 0.1m, 120, null), "main");
        await Append(JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, []));
        await Append(JobEventTypes.JobCompleted, new JobCompleted(true, ["main"], []));

        var opts = Options.Create(new CapatazOptions { Memory = memoryOptions });
        await Build.RepoMemoryConsolidator(events, memory, opts, TimeProvider.System, ollama, openRouter)
            .ConsolidateAsync("j1", CancellationToken.None);

        return memory.Items;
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
        Assert.All(items, i =>
        {
            Assert.Equal((MemoryStatuses.Active, "synthesis:ollama"), (i.Status, i.Origin));
            Assert.Equal(["README.md"], i.Files.AsEnumerable());
        });
    }

    [Fact]
    public async Task A_local_only_repository_is_synthesized_by_ollama_alone()
    {
        using var dir = new TempDir("capataz-mem-providers-local");
        var ollama = new FakeOllama(Lessons("ollama"));
        var openRouter = new FakeOpenRouter(Lessons("openrouter"));

        var items = await RunAsync(
            dir, new RepoMemoryOptions { Providers = ["openrouter", "ollama"] }, ollama, openRouter, localOnly: true);

        Assert.Equal(1, ollama.Calls);
        Assert.Equal(0, openRouter.Calls);
        Assert.Equal(2, items.Count);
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
