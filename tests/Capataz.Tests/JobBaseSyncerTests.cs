using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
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
        _worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        _dbFactory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await _dbFactory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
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
        string branch, string file, string content, string? testCommand = null, bool accepted = false,
        string kind = JobKinds.Code, string? baseCommit = null)
    {
        baseCommit ??= _repo.InitialCommit;
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        if (accepted)
            await _store.AppendAsync(jobId, JobEventTypes.JobAccepted,
                new JobAccepted(new CreateJobRequest(_repo.Path, "Add feature", testCommand, null, ["dsh", "claude"], "HEAD", false)),
                scope);
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Add feature", testCommand, null, ["dsh", "claude"], "HEAD", baseCommit, false, Kind: kind),
            scope);
        if (branch.Length == 0)
            branch = JobScheduler.BranchName(jobId, "integration");

        var wt = Path.Combine(_data.Path, "seed-" + jobId[^8..]);
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, wt, branch, baseCommit);
        await File.WriteAllTextAsync(Path.Combine(wt, file), content);
        var commit = (await _worktrees.CommitAllAsync(wt, "feature commit"))!.Commit;
        await _worktrees.RemoveWorktreeAsync(_repo.Path, wt);

        await _store.AppendAsync(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(branch, commit), scope);
        if (kind == JobKinds.General)
            await _store.AppendAsync(jobId, JobEventTypes.TextFinished,
                new TextFinished(new CriticReview(true, "ok", [], "gemini", 1), null, Unverified: false, commit), scope);
        await _store.AppendAsync(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, [], [branch], branch, commit), scope);
        return jobId;
    }

    private async Task AdvanceHeadAsync(string file = "upstream.txt", string content = "new upstream\n")
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, file), content);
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
            await Task.Delay(10);
        }
        throw new TimeoutException($"No {type} for job {jobId}.");
    }

    private JobBaseSyncer CreateSyncer(IWorker? rung1 = null, bool streaming = false)
    {
        var options = Options.Create(new CapatazOptions());
        var registry = new WorkerRegistry(rung1 is null ? [] : [rung1]);
        var verifier = new Verifier(_worktrees);
        var jobVerifier = new JobVerifier(verifier, _worktrees, _store, options, _paths);
        var repair = Build.RepairEngine(
            registry,
            new FakeWorker(new FakeWorkerOptions { Name = "claude", MakeChanges = false }),
            _worktrees,
            verifier,
            _store,
            _paths,
            options);
        return streaming
            ? Build.JobBaseSyncer(_store, _worktrees, jobVerifier, repair, _paths, options, verifier, _hub)
            : Build.JobBaseSyncer(_store, _worktrees, jobVerifier, repair, _paths, options);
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
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
    public async Task Returns_already_up_to_date_when_HEAD_did_not_move()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-uptodate", "feature.txt", "ok\n");
        var syncer = CreateSyncer();

        var result = await syncer.SyncAsync(jobId);

        Assert.Equal(SyncStatuses.AlreadyUpToDate, result.Status);
        Assert.False(result.Repaired);
    }

    [Fact]
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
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

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("other.md", false)]
    [InlineData("report.md", true)]
    public async Task A_clean_sync_drops_the_verdict_of_a_text_only_when_it_changed_a_delivered_file(string upstream, bool unverified)
    {
        const string lines = "title\n1\n2\n3\n4\n5\n6\n7\n";
        await AdvanceHeadAsync("report.md", lines + "end\n");
        var start = (await _worktrees.ResolveCommitAsync(_repo.Path, "HEAD"))!;
        var jobId = await SeedCompletedJobAsync("capataz/integ-text", "report.md", lines + "written by the job\n",
            kind: JobKinds.General, baseCommit: start);
        Assert.False(JobProjection.Fold(await _store.ReadJobAsync(jobId), DateTimeOffset.UtcNow).Unverified);
        await AdvanceHeadAsync(upstream, (lines + "end\n").Replace("title", "another title"));

        var result = await CreateSyncer().SyncAsync(jobId);

        Assert.Equal((SyncStatuses.Ok, false), (result.Status, result.Repaired));
        Assert.Equal(unverified, JobProjection.Fold(await _store.ReadJobAsync(jobId), DateTimeOffset.UtcNow).Unverified);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_whose_tests_fail_leaves_the_branch_where_it_was(bool repairCommits)
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-back", "report.md", "text\n",
            testCommand: "git cat-file -e HEAD:never.txt", kind: JobKinds.General);
        var before = await _worktrees.ResolveCommitAsync(_repo.Path, "capataz/integ-back");
        await AdvanceHeadAsync();
        var syncer = CreateSyncer(repairCommits
            ? new FakeWorker(new FakeWorkerOptions { Name = "dsh", FileName = "try.md", Content = "try\n" }) : null);

        var result = await syncer.SyncAsync(jobId);

        Assert.Equal(SyncStatuses.Failed, result.Status);
        Assert.Equal(before, await _worktrees.ResolveCommitAsync(_repo.Path, "capataz/integ-back"));
        // The next one tries again, instead of finding the base already there.
        Assert.Equal(SyncStatuses.Failed, (await syncer.SyncAsync(jobId)).Status);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_second_sync_while_the_first_runs_is_refused()
    {
        var jobId = await SeedCompletedJobAsync("capataz/integ-overlap", "report.md", "text\n",
            testCommand: "git cat-file -e HEAD:never.txt", kind: JobKinds.General);
        await AdvanceHeadAsync();
        // The repair starts with the merge of the base already on the branch.
        var worker = new HeldWorker();
        var syncer = CreateSyncer(worker);

        var first = syncer.SyncAsync(jobId);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var second = await syncer.SyncAsync(jobId);
        var started = await syncer.StartAsync(jobId);
        worker.Release.SetResult();

        Assert.Equal(SyncStatuses.Failed, (await first).Status);
        Assert.Equal((SyncStatuses.AlreadySyncing, JobBaseSyncStartStatus.AlreadySyncing), (second.Status, started.Status));
        var events = await _store.ReadJobAsync(jobId);
        Assert.StartsWith(SyncStatuses.Failed, Assert.Single(events, e => e.Type == JobEventTypes.JobSynced).GetPayload<JobSynced>().Reason);
        Assert.Equal(_repo.InitialCommit, JobProjection.Fold(events, DateTimeOffset.UtcNow).BaseCommit);
        // The first one let the job go.
        Assert.Equal(SyncStatuses.Failed, (await syncer.SyncAsync(jobId)).Status);
    }

    /// <summary>Changes nothing, and does not finish until it is told to.</summary>
    private sealed class HeldWorker : IWorker
    {
        private readonly FakeWorker _inner = new(new FakeWorkerOptions { Name = "dsh", MakeChanges = false });

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => _inner.Name;

        public async Task<WorkerResult> RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await _inner.RunAsync(workingDirectory, prompt, timeLimit, onProgress, cancellationToken, settings);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_sync_worktree_that_cannot_be_removed_leaves_the_branch_where_it_was()
    {
        if (!OperatingSystem.IsWindows())
            return; // Only Windows refuses to delete an open file.
        var jobId = await SeedCompletedJobAsync("capataz/integ-locked", "report.md", "text\n");
        var before = await _worktrees.ResolveCommitAsync(_repo.Path, "capataz/integ-locked");
        await AdvanceHeadAsync();

        var sync = CreateSyncer().SyncAsync(jobId);
        FileStream? held = null;
        while (held is null && !sync.IsCompleted)
        {
            var file = Directory.Exists(_paths.WorktreesDirectory)
                ? Directory.EnumerateDirectories(_paths.WorktreesDirectory, "sync-*").Select(d => Path.Combine(d, "report.md")).FirstOrDefault(File.Exists) : null;
            try { held = file is null ? null : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
            catch (IOException) { /* git still writes it */ }
            await Task.Yield();
        }
        using (held)
            await Assert.ThrowsAnyAsync<Exception>(() => sync);

        Assert.Equal(before, await _worktrees.ResolveCommitAsync(_repo.Path, "capataz/integ-locked"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Slow")]
    public async Task A_failed_sync_keeps_a_commit_somebody_else_put_on_the_branch_and_drops_the_verdict(bool wait)
    {
        await AdvanceHeadAsync("report.md", "of somebody else\n");
        var foreign = (await _worktrees.ResolveCommitAsync(_repo.Path, "HEAD"))!;
        await _repo.Git.RunCheckedAsync(_repo.Path, ["reset", "-q", "--hard", _repo.InitialCommit]);
        // The test command moves the branch while the sync runs, and then fails.
        var jobId = await SeedCompletedJobAsync("capataz/integ-foreign", "report.md", "text\n",
            testCommand: $"git update-ref refs/heads/capataz/integ-foreign {foreign} && git cat-file -e HEAD:never.txt",
            kind: JobKinds.General);
        await AdvanceHeadAsync();

        if (wait)
            Assert.Equal(SyncStatuses.Failed, (await CreateSyncer().SyncAsync(jobId)).Status);
        else
            await CreateSyncer().StartAsync(jobId);

        var state = JobProjection.Fold(await WaitForEventAsync(jobId, JobEventTypes.JobSynced), DateTimeOffset.UtcNow);
        Assert.StartsWith(SyncStatuses.Failed, state.LastSync!.Reason);
        Assert.Equal(foreign, await _worktrees.ResolveCommitAsync(_repo.Path, "capataz/integ-foreign"));
        Assert.True(state.Unverified);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_file_the_repair_of_a_sync_creates_in_an_ignored_output_folder_is_delivered()
    {
        await AdvanceHeadAsync(".gitignore", "out/*\n!out/keep.md\n");
        Directory.CreateDirectory(Path.Combine(_repo.Path, "out"));
        await AdvanceHeadAsync("out/keep.md", "kept\n");
        var start = (await _worktrees.ResolveCommitAsync(_repo.Path, "HEAD"))!;
        var jobId = await SeedCompletedJobAsync("", "report.md", "text\n",
            testCommand: "git cat-file -e HEAD:out/new.md", kind: JobKinds.General, baseCommit: start);
        await AdvanceHeadAsync();

        var worker = new FakeWorker(new FakeWorkerOptions { Name = "dsh", FileName = "out/new.md", Content = "new\n" });
        var result = await CreateSyncer(worker).SyncAsync(jobId);

        Assert.True(result.Status == SyncStatuses.Ok, result.Reason);
        Assert.Contains("out/new.md", await _worktrees.ListFilesAsync(_repo.Path, result.IntegrationCommit!));
    }

    [Fact]
    public async Task Initializer_tracks_interrupted_job_ids_for_AutoResumeInterrupted()
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Long job", null, null, ["dsh"], "HEAD", _repo.InitialCommit, false),
            new EventScope(jobId, null));

        var initializer = new CapatazInitializer(
            _dbFactory, _store, new TaskQueue(), _worktrees, _paths, TimeProvider.System, NullLogger<CapatazInitializer>.Instance);
        await initializer.InitializeAsync();

        Assert.Contains(jobId, initializer.InterruptedJobIds);
        var state = JobProjection.Fold(await _store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(CapatazInitializer.InterruptedReason, state.Reason);
    }
}
