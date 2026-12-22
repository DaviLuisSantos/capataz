using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public class ArtifactReaperTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = UsageEnv.Utc(2026, 1, 1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Env(ArtifactReaper Reaper, ArtifactStore Artifacts, SqliteEventStore Events, Clock Clock, TempDir Dir)
    {
        public async Task<ArtifactStored> StoreAsync(string name, string role, byte content, string jobId = "job")
        {
            var path = Path.Combine(Dir.Path, name);
            await File.WriteAllBytesAsync(path, [content]);
            return (await Artifacts.StoreAsync(jobId, path, name, role, null, null, null, CancellationToken.None))!;
        }

        public Task<int> SweepAsync() => Reaper.SweepAsync(CancellationToken.None);

        public async Task<string[]> PrunedAsync(string jobId = "job") => (await Events.ReadJobAsync(jobId))
            .Where(e => e.Type == JobEventTypes.ArtifactPruned)
            .Select(e => e.GetPayload<ArtifactPruned>().Id)
            .ToArray();
    }

    private static async Task<Env> CreateAsync(TempDir dir, CapatazOptions? options = null)
    {
        var paths = new DataPaths(Path.Combine(dir.Path, "data"));
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var clock = new Clock();
        var events = new SqliteEventStore(factory, new TaskEventHub(), clock);
        var wrapped = Microsoft.Extensions.Options.Options.Create(options ?? new CapatazOptions());
        var artifacts = new ArtifactStore(paths, events, wrapped);
        return new Env(new ArtifactReaper(artifacts, events, paths, wrapped, clock), artifacts, events, clock, dir);
    }

    [Fact]
    public async Task Intermediates_older_than_the_limit_are_pruned_and_finals_stay()
    {
        using var dir = new TempDir();
        var env = await CreateAsync(dir);
        var old = await env.StoreAsync("old", ArtifactRoles.Intermediate, 1);
        var final = await env.StoreAsync("final", ArtifactRoles.Final, 2);
        env.Clock.Now = UsageEnv.Utc(2026, 1, 7);
        await env.StoreAsync("recent", ArtifactRoles.Intermediate, 3);
        env.Clock.Now = UsageEnv.Utc(2026, 1, 9);

        Assert.Equal(1, await env.SweepAsync());

        Assert.Equal(new[] { old.Id }, await env.PrunedAsync());
        Assert.NotNull(env.Artifacts.PathOf(final.Sha256));
        Assert.Null(env.Artifacts.PathOf(old.Sha256));
    }

    [Fact]
    public async Task A_blob_shared_by_a_live_artifact_is_not_deleted()
    {
        using var dir = new TempDir();
        var env = await CreateAsync(dir);
        var intermediate = await env.StoreAsync("a", ArtifactRoles.Intermediate, 1);
        await env.StoreAsync("b", ArtifactRoles.Final, 1);
        env.Clock.Now = UsageEnv.Utc(2026, 2, 1);

        Assert.Equal(1, await env.SweepAsync());

        Assert.NotNull(env.Artifacts.PathOf(intermediate.Sha256));
    }

    [Fact]
    public async Task Over_the_total_quota_the_oldest_previews_go_first()
    {
        using var dir = new TempDir();
        var options = new CapatazOptions();
        options.Artifacts.MaxTotalGb = 1;
        var env = await CreateAsync(dir, options);
        await env.StoreAsync("seed", ArtifactRoles.Final, 1);

        // Sizes come from the log, so no large file is needed.
        async Task AddAsync(string id, string role, int day)
        {
            env.Clock.Now = UsageEnv.Utc(2026, 1, day);
            await env.Events.AppendAsync("job", JobEventTypes.ArtifactStored,
                new ArtifactStored(id, id, role, "video/mp4", 400L * 1024 * 1024, id.PadRight(64, '0'), 1));
        }

        await AddAsync("a", ArtifactRoles.Intermediate, 1);
        await AddAsync("b", ArtifactRoles.Preview, 2);
        await AddAsync("c", ArtifactRoles.Preview, 3);

        Assert.Equal(1, await env.SweepAsync());

        Assert.Equal(new[] { "b" }, await env.PrunedAsync());
    }

    [Fact]
    public async Task A_discarded_job_loses_its_artifacts()
    {
        using var dir = new TempDir();
        var env = await CreateAsync(dir);
        var gone = await env.StoreAsync("a", ArtifactRoles.Final, 1, "gone");
        await env.StoreAsync("b", ArtifactRoles.Final, 2);
        await env.Events.AppendAsync("gone", JobEventTypes.JobDiscarded, new JobDiscarded([]));

        Assert.Equal(1, await env.SweepAsync());

        Assert.Equal(new[] { gone.Id }, await env.PrunedAsync("gone"));
        Assert.Empty(await env.PrunedAsync());
    }
}
