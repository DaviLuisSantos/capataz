using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public class JobVerifierArtifactsTests : IDisposable
{
    private readonly TempDir _data = new("capataz-verify-artifacts");

    public void Dispose() => _data.Dispose();

    /// <summary>Only the <c>motion</c> kind declares an output.</summary>
    private sealed class MotionOutputs : IKindRegistry
    {
        public KindDefinition Resolve(string kind, RepoConfig? repo) =>
            new(kind, null, null, [], kind == "motion" ? [new OutputSpec("*.out", ArtifactRoles.Final)] : [], [], null);
    }

    private async Task<SqliteEventStore> NewStoreAsync(DataPaths paths)
    {
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        return new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
    }

    [Fact]
    public async Task A_job_whose_kind_declares_outputs_collects_them_after_the_command()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var paths = new DataPaths(_data.Path);
        var store = await NewStoreAsync(paths);
        await store.AppendAsync("job", JobEventTypes.JobCreated,
            new JobCreated(repo.Path, "prompt", null, null, [], "HEAD", repo.InitialCommit, false, Kind: "motion"),
            new EventScope("job", null), CancellationToken.None);
        var verifier = Build.JobVerifier(new WorktreeManager(repo.Git, Build.Reaper()), store, paths, kinds: new MotionOutputs());

        var result = await verifier.VerifyAsync("job", repo.Path, repo.InitialCommit, "echo frame> video.out", CancellationToken.None);

        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
        var stored = (await store.ReadJobAsync("job", 0, CancellationToken.None))
            .Single(e => e.Type == JobEventTypes.ArtifactStored)
            .GetPayload<ArtifactStored>();
        Assert.Equal("video.out", stored.Name);
        Assert.Equal("verify", stored.Stage);
    }

    [Fact]
    public async Task A_code_job_passes_no_callback()
    {
        var paths = new DataPaths(_data.Path);
        var store = await NewStoreAsync(paths);
        var verifier = Build.JobVerifier(new WorktreeManager(new GitClient(), Build.Reaper()), store, paths);

        var callback = await verifier.CollectionAsync("job", _data.Path, CancellationToken.None);

        Assert.Null(callback);
    }
}
