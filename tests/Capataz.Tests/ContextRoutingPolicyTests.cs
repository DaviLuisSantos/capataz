using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The repair worker choice leaves out a worker whose window is too small for the job's prompt.</summary>
public class ContextRoutingPolicyTests : IAsyncLifetime
{
    private static readonly string[] Names = ["dsh", "twin", "codex"];

    private readonly TempDir _data = new("capataz-ctxpolicy");
    private readonly CapatazOptions _options = new();
    private SqliteEventStore _store = null!;

    public async Task InitializeAsync()
    {
        var paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
    }

    public Task DisposeAsync()
    {
        _data.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(null, "codex")] // size unknown: the other family, as before
    [InlineData(10_000, "codex")] // fits the small window
    [InlineData(100_000, "twin")] // does not fit codex, so the same-family worker is picked
    public async Task Cross_model_repair_skips_a_worker_with_a_window_too_small(int? promptTokens, string expected)
    {
        _options.Repair.Rung1Attempts = 1;
        _options.Workers["twin"] = new WorkerEntryOptions { ModelFamily = "deepseek", CostRank = 15, CheapRepair = true };
        _options.Workers["codex"] = new WorkerEntryOptions { MaxContextTokens = 50_000 };
        await _store.AppendAsync(
            "job", JobEventTypes.JobCreated,
            new JobCreated("repo", "Do it", null, null, Names, "HEAD", "abc", false, PromptTokens: promptTokens),
            new EventScope("job", null));
        var registry = new WorkerRegistry(Names.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n })));
        var policy = Build.ModelPolicy(_store, Options.Create(_options), null, Build.WorkerCatalog(registry, Options.Create(_options)));

        var choice = await policy.ChooseAsync(
            new PolicyRequest(CallRole.Repair, "job", "A", 2, 1, "dsh", null, null, Names, false, RouteReasons.Repair,
                ExcludedWorkers: ["dsh"]),
            CancellationToken.None);

        Assert.True(choice.Proceed);
        Assert.Equal(expected, choice.Route.Worker);
    }
}
