using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public sealed class IntegrationFastPathTests : IAsyncLifetime
{
    private readonly TempDir _data = new("capataz-integ-fast");
    private TempGitRepo _repo = null!;
    private DataPaths _paths = null!;
    private WorktreeManager _wt = null!;
    private IEventStore _store = null!;
    private JobIntegrator _integrator = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _paths = new DataPaths(_data.Path);
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        _wt = new WorktreeManager(_repo.Git, Build.Reaper());
        _integrator = new JobIntegrator(_wt, _paths, _store);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private async Task<string> GitAsync(params string[] args) => (await _repo.Git.RunCheckedAsync(_repo.Path, args)).Trim();

    private async Task<string> BranchWithFileAsync(string branch, string file)
    {
        var path = Path.Combine(_data.Path, "src-" + branch.Replace('/', '_'));
        await _wt.CreateBranchWorktreeAsync(_repo.Path, path, branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, file), file + "\n");
        await _wt.CommitAllAsync(path, "change " + file);
        await _wt.RemoveWorktreeAsync(_repo.Path, path);
        return branch;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Single_branch_points_the_integration_branch_at_the_subtask_commit_without_a_worktree()
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var a = await BranchWithFileAsync("capataz/fast-a", "a.txt");
        var subtaskCommit = await GitAsync("rev-parse", a);

        var outcome = await _integrator.IntegrateAsync(
            new IntegrationRequest(jobId, _repo.Path, "HEAD", _repo.InitialCommit, [a]), CancellationToken.None);

        Assert.Equal(IntegrationStatus.Merged, outcome.Status);
        Assert.Equal(subtaskCommit, outcome.Commit);
        Assert.Equal(subtaskCommit, await GitAsync("rev-parse", outcome.Branch));
        // No merge commit: the single parent is the base commit.
        Assert.Equal(_repo.InitialCommit, await GitAsync("rev-parse", outcome.Branch + "^"));
        Assert.False(Directory.Exists(_paths.WorktreesDirectory) && Build.WorktreesIn(_paths.WorktreesDirectory).Any());
        Assert.Equal(["integration.started", "integration.merged"],
            (await _store.ReadJobAsync(jobId)).Select(e => e.Type).ToList());
    }
}
