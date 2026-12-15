using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class JobBaseSyncerTests : IAsyncLifetime
{
    private readonly TempDir _data = new("capataz-sync-base");
    private TempGitRepo _repo = null!;
    private WorktreeManager _worktrees = null!;
    private SqliteEventStore _store = null!;
    private DataPaths _paths = null!;
    private PooledDbContextFactory<CapatazDbContext> _dbFactory = null!;
    private TaskEventHub _hub = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _worktrees = new WorktreeManager(_repo.Git);
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        _dbFactory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await _dbFactory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
        _hub = new TaskEventHub();
        _store = new SqliteEventStore(_dbFactory, _hub, TimeProvider.System);
    }

    public Task DisposeAsync()
    {
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private async Task<string> SeedCompletedJobAsync(
        string branch, string file, string content, string? testCommand = null, bool accepted = false)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        if (accepted)
            await _store.AppendAsync(jobId, JobEventTypes.JobAccepted,
                new JobAccepted(new CreateJobRequest(_repo.Path, "Add feature", testCommand, null, ["dsh", "claude"], "HEAD", false)),
                scope);
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Add feature", testCommand, null, ["dsh", "claude"], "HEAD", _repo.InitialCommit, false),
            scope);

        var wt = Path.Combine(_data.Path, "seed-" + jobId[^8..]);
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, wt, branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(wt, file), content);
        var commit = (await _worktrees.CommitAllAsync(wt, "feature commit"))!.Commit;
        await _worktrees.RemoveWorktreeAsync(_repo.Path, wt);

        await _store.AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit), scope);
        await _store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], [branch], branch, commit), scope);
        return jobId;
    }

    private async Task AdvanceHeadAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "upstream.txt"), "new upstream\n");
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "upstream commit"]);
    }

    private async Task<IReadOnlyList<TaskEvent>> WaitForEventAsync(string jobId, string type)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var events = await _store.ReadJobAsync(jobId);
            if (events.Any(e => e.Type == type))
                return events;
            await Task.Delay(50);
        }
        throw new TimeoutException($"No {type} for job {jobId}.");
    }

    private JobBaseSyncer CreateSyncer(IWorker? rung1 = null, bool streaming = false)
    {
        var options = Options.Create(new CapatazOptions());
        var registry = new WorkerRegistry(rung1 is null ? [] : [rung1]);
        var verifier = new Verifier(_worktrees);
        var jobVerifier = new JobVerifier(verifier, _worktrees, _store, options, _paths);
        var repair = new RepairEngine(
            registry,
            new FakeWorker(new FakeWorkerOptions { Name = "claude", MakeChanges = false }),
            _worktrees,
            verifier,
            _store,
            _paths,
            options);
        return streaming
            ? new JobBaseSyncer(_store, _worktrees, jobVerifier, repair, _paths, options, verifier, _hub)
            : new JobBaseSyncer(_store, _worktrees, jobVerifier, repair, _paths, options);
    }

    [Fact]
    public async Task Start_answers_not_found_for_an_unknown_job()
    {
        var start = await CreateSyncer().StartAsync("nope");

        Assert.Equal(JobBaseSyncStartStatus.NotFound, start.Status);
    }

    [Fact]
    public async Task Start_answers_running_while_the_job_has_not_finished()
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        await _store.AppendAsync(jobId, JobEventTypes.JobAccepted,
            new JobAccepted(new CreateJobRequest(_repo.Path, "Still preparing", null, null, null, null, null)),
            new EventScope(jobId, null));

        var start = await CreateSyncer().StartAsync(jobId);

        Assert.Equal(JobBaseSyncStartStatus.Running, start.Status);
        Assert.DoesNotContain(await _store.ReadJobAsync(jobId), e => e.Type == JobEventTypes.JobSyncStarted);
    }

    [Fact]
    public async Task Start_syncs_in_the_background_between_sync_started_and_job_synced()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-start", "feature.txt", "ok\n");
        await AdvanceHeadAsync();
        var newHead = (await _worktrees.ResolveCommitAsync(_repo.Path, "HEAD"))!;

        var start = await CreateSyncer().StartAsync(jobId);

        Assert.Equal(JobBaseSyncStartStatus.Started, start.Status);
        // job.sync.started is written before StartAsync returns: the job already shows as syncing.
        var types = (await _store.ReadJobAsync(jobId)).Select(e => e.Type).ToList();
        Assert.Contains(JobEventTypes.JobSyncStarted, types);

        var events = await WaitForEventAsync(jobId, JobEventTypes.JobSynced);
        Assert.True(events.Select(e => e.Type).ToList().IndexOf(JobEventTypes.JobSyncStarted)
            < events.Select(e => e.Type).ToList().IndexOf(JobEventTypes.JobSynced));
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        Assert.False(state.Syncing);
        Assert.Equal(newHead, state.BaseCommit);
        Assert.NotNull(state.LastSync);
    }

    [Fact]
    public async Task Start_ends_the_syncing_state_when_the_job_is_already_up_to_date()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-start-uptodate", "feature.txt", "ok\n");

        var start = await CreateSyncer().StartAsync(jobId);

        Assert.Equal(JobBaseSyncStartStatus.Started, start.Status);
        var state = JobProjection.Fold(await WaitForEventAsync(jobId, JobEventTypes.JobSynced), DateTimeOffset.UtcNow);
        Assert.False(state.Syncing);
        Assert.Equal(SyncStatuses.AlreadyUpToDate, state.LastSync!.Reason);
        Assert.Equal(_repo.InitialCommit, state.BaseCommit);
    }

    [Fact]
    public async Task Syncs_a_job_whose_log_starts_with_job_accepted()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-accepted", "feature.txt", "ok\n", accepted: true);
        await AdvanceHeadAsync();

        var result = await CreateSyncer().SyncAsync(jobId);

        Assert.Equal(SyncStatuses.Ok, result.Status);
    }

    [Fact]
    public async Task Streams_the_verification_output_live_when_it_has_the_hub()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-stream", "feature.txt", "ok\n", testCommand: "echo capataz-sync-output");
        await AdvanceHeadAsync();
        using var subscription = _hub.SubscribeAll();

        var result = await CreateSyncer(streaming: true).SyncAsync(jobId);

        Assert.Equal(SyncStatuses.Ok, result.Status);
        var lines = new List<string>();
        while (subscription.Reader.TryRead(out var e))
            if (e.Type == EventTypes.VerifyOutput && e.JobId == jobId)
                lines.Add(e.Data.GetProperty("line").GetString() ?? "");
        Assert.Contains(lines, l => l.Contains("capataz-sync-output"));
        var types = (await _store.ReadJobAsync(jobId)).Select(e => e.Type).ToList();
        Assert.Contains(JobEventTypes.JobVerifyStarted, types);
        Assert.Contains(JobEventTypes.JobVerifyFinished, types);
    }

    [Fact]
    public async Task Returns_already_up_to_date_when_HEAD_did_not_move()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-uptodate", "feature.txt", "ok\n");
        var syncer = CreateSyncer();

        var result = await syncer.SyncAsync(jobId);

        Assert.Equal(SyncStatuses.AlreadyUpToDate, result.Status);
        Assert.False(result.Repaired);
    }

    [Fact]
    public async Task Syncs_cleanly_with_moved_HEAD_and_updates_job_state()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-clean", "feature.txt", "ok\n");

        // Advance main HEAD on a non-conflicting file.
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "upstream.txt"), "new upstream\n");
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "upstream commit"]);
        var newHead = (await _worktrees.ResolveCommitAsync(_repo.Path, "HEAD"))!;

        var result = await CreateSyncer().SyncAsync(jobId);

        Assert.Equal(SyncStatuses.Ok, result.Status);
        Assert.False(result.Repaired);
        Assert.Equal(newHead, result.BaseCommit);
        Assert.NotNull(result.IntegrationCommit);

        var state = JobProjection.Fold(await _store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(newHead, state.BaseCommit);
        Assert.Equal(result.IntegrationCommit, state.IntegrationCommit);
    }

    [Fact]
    public async Task Conflict_during_sync_delegates_to_RepairEngine()
    {
        var branch = "capataz/integ-conflict";
        var jobId = await SeedCompletedJobAsync(branch, "shared.txt", "branch change\n");

        // Conflicting change on HEAD.
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "shared.txt"), "main conflict\n");
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "conflicting head"]);

        var resolver = new FakeWorker(new FakeWorkerOptions { Name = "dsh", FileName = "shared.txt", Content = "merged cleanly\n" });
        var result = await CreateSyncer(resolver).SyncAsync(jobId);

        Assert.Equal(SyncStatuses.Ok, result.Status);
        Assert.True(result.Repaired);
        Assert.NotNull(result.IntegrationCommit);
    }

    [Fact]
    public async Task Initializer_tracks_interrupted_job_ids_for_AutoResumeInterrupted()
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Long job", null, null, ["dsh"], "HEAD", _repo.InitialCommit, false),
            new EventScope(jobId, null));

        var initializer = new CapatazInitializer(
            _dbFactory, _store, new TaskQueue(), _worktrees, _paths, NullLogger<CapatazInitializer>.Instance);
        await initializer.InitializeAsync();

        Assert.Contains(jobId, initializer.InterruptedJobIds);
        var state = JobProjection.Fold(await _store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(CapatazInitializer.InterruptedReason, state.Reason);
    }
}
