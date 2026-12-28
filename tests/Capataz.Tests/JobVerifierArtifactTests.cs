using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class JobVerifierArtifactTests : IAsyncLifetime
{
    private TempDir _data = null!;
    private TempGitRepo _repo = null!;
    private DataPaths _paths = null!;
    private WorktreeManager _wt = null!;
    private IEventStore _store = null!;
    private ArtifactCollector _collector = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _data = new TempDir("capataz-jobverifier-artifacts");
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        _wt = new WorktreeManager(_repo.Git, Build.Reaper());
        _collector = Build.ArtifactCollector(_paths, _store);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private JobVerifier CreateVerifier(CapatazOptions? options = null) =>
        new(new Verifier(_wt), _wt, _store, Options.Create(options ?? new CapatazOptions { FocusedIntegration = false }),
            _paths, new KindRegistry(), _collector);

    [Fact]
    public async Task VerifyQuietAsync_forwards_afterRun_before_cleanup()
    {
        var verifier = CreateVerifier();
        var seenInWorktree = false;

        var result = await verifier.VerifyQuietAsync(
            "job-quiet-1", _repo.Path, _repo.InitialCommit, "echo produced> quiet.txt", "quiet",
            CancellationToken.None,
            afterRun: (worktree, _) =>
            {
                seenInWorktree = File.Exists(Path.Combine(worktree, "quiet.txt"));
                return Task.CompletedTask;
            });

        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
        Assert.True(seenInWorktree);
        Assert.Empty(await _store.ReadJobAsync("job-quiet-1", 0, CancellationToken.None));
    }

    [Fact]
    public async Task VerifyQuietWithCommandAsync_forwards_afterRun_and_collects_artifacts()
    {
        var verifier = CreateVerifier();
        const string jobId = "job-quiet-cmd";

        var (result, startedCommand) = await verifier.VerifyQuietWithCommandAsync(
            jobId, _repo.Path, _repo.InitialCommit, "echo frame> frame.txt", "quiet-cmd",
            CancellationToken.None,
            afterRun: (worktree, token) => _collector.CollectAsync(
                jobId, worktree, [new OutputSpec("frame.txt", ArtifactRoles.Preview)], null, "verify", token));

        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
        Assert.Equal("echo frame> frame.txt", startedCommand);
        var events = await _store.ReadJobAsync(jobId, 0, CancellationToken.None);
        var stored = Assert.Single(events, e => e.Type == JobEventTypes.ArtifactStored).GetPayload<ArtifactStored>();
        Assert.Equal("frame.txt", stored.Name);
        Assert.Equal(ArtifactRoles.Preview, stored.Role);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobVerifyStarted);
    }

    [Fact]
    public async Task ReuseAsync_keeps_four_parameter_delegate_compatibility_and_records_reused()
    {
        var verifier = CreateVerifier();
        // Matches RepairUndo's delegate signature without requiring any overload wrapper.
        Func<string, string, string, VerificationResult, Task<VerificationResult>> recordTest = verifier.ReuseAsync;
        var verified = new VerificationResult(true, 0, false, false, TimeSpan.Zero, ["all green"]);

        var result = await recordTest("job-reuse-compat", _repo.InitialCommit, "echo ok", verified);

        Assert.True(result.Passed);
        var events = await _store.ReadJobAsync("job-reuse-compat", 0, CancellationToken.None);
        Assert.Single(events, e => e.Type == JobEventTypes.JobVerifyStarted);
        var finished = Assert.Single(events, e => e.Type == JobEventTypes.JobVerifyFinished).GetPayload<JobVerifyFinished>();
        Assert.True(finished.Reused);
        Assert.True(finished.Passed);
    }

    [Fact]
    public async Task ReuseAsync_with_afterRun_collects_artifacts_when_provided()
    {
        var verifier = CreateVerifier();
        const string jobId = "job-reuse-collect";
        var worktree = Path.Combine(_data.Path, "reused-wt");
        Directory.CreateDirectory(Path.Combine(worktree, "out"));
        File.WriteAllText(Path.Combine(worktree, "out", "report.txt"), "ok");
        var verified = new VerificationResult(true, 0, false, false, TimeSpan.Zero, ["passed"]);

        var result = await verifier.ReuseAsync(
            jobId, _repo.InitialCommit, "echo ok", verified,
            afterRun: (wt, token) => _collector.CollectAsync(
                jobId, wt, [new OutputSpec("out/*.txt", ArtifactRoles.Final)], null, "verify", token),
            worktreePath: worktree,
            ct: CancellationToken.None);

        Assert.True(result.Passed);
        var events = await _store.ReadJobAsync(jobId, 0, CancellationToken.None);
        var stored = Assert.Single(events, e => e.Type == JobEventTypes.ArtifactStored).GetPayload<ArtifactStored>();
        Assert.Equal("out/report.txt", stored.Name);
        var finished = Assert.Single(events, e => e.Type == JobEventTypes.JobVerifyFinished).GetPayload<JobVerifyFinished>();
        Assert.True(finished.Reused);
    }

    [Fact]
    public async Task ReuseAsync_with_failing_afterRun_keeps_verification_result_and_notes_error()
    {
        var verifier = CreateVerifier();
        const string jobId = "job-reuse-err";
        var verified = new VerificationResult(true, 0, false, false, TimeSpan.Zero, ["passed"]);

        var result = await verifier.ReuseAsync(
            jobId, _repo.InitialCommit, "echo ok", verified,
            afterRun: (_, _) => throw new InvalidOperationException("storage unavailable"));

        Assert.True(result.Passed);
        Assert.Contains(result.OutputTail, line => line.Contains("storage unavailable", StringComparison.Ordinal));
        var events = await _store.ReadJobAsync(jobId, 0, CancellationToken.None);
        var finished = Assert.Single(events, e => e.Type == JobEventTypes.JobVerifyFinished).GetPayload<JobVerifyFinished>();
        Assert.True(finished.Passed);
        Assert.True(finished.Reused);
    }

    [Fact]
    public async Task VerifyQuietAsync_on_adopted_folder_syncs_large_files_into_worktree()
    {
        using var folder = new TempDir("capataz-verify-adopted");
        var mediaDir = Path.Combine(folder.Path, "media");
        Directory.CreateDirectory(mediaDir);
        File.WriteAllText(Path.Combine(mediaDir, "raw.bin"), new string('a', 1_100_000));

        var options = Options.Create(new CapatazOptions
        {
            FocusedIntegration = false,
            PlainFolders = new PlainFolderOptions { MaxTrackedFileMb = 1 },
        });
        var git = new GitClient();
        var worktrees = new WorktreeManager(git, Build.Reaper());
        var adopted = await new FolderAdoption(git, worktrees, _paths, options).AdoptAsync(folder.Path, [], CancellationToken.None);
        var verifier = new JobVerifier(new Verifier(worktrees), worktrees, _store, options, _paths, new KindRegistry(), _collector);
        var seenInAfterRun = false;

        var checkCommand = OperatingSystem.IsWindows()
            ? "if exist media\\raw.bin (exit 0) else (exit 1)"
            : "test -f media/raw.bin";
        var result = await verifier.VerifyQuietAsync(
            "job-adopted-verify", folder.Path, adopted.Commit, checkCommand, "adopted", CancellationToken.None,
            afterRun: (wt, _) =>
            {
                seenInAfterRun = File.Exists(Path.Combine(wt, "media", "raw.bin"));
                return Task.CompletedTask;
            });

        Assert.True(result.Passed, string.Join('\n', result.OutputTail));
        Assert.True(seenInAfterRun);
    }
}
