using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class IntegrationTests : IAsyncLifetime
{
    private readonly TempDir _data = new("capataz-integ");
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

    private static string NewJobId() => Guid.CreateVersion7().ToString("N");

    private async Task<string> BranchWithFileAsync(string branch, string file, string content)
    {
        var path = Path.Combine(_data.Path, "src-" + branch.Replace('/', '_'));
        await _wt.CreateBranchWorktreeAsync(_repo.Path, path, branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, file), content);
        await _wt.CommitAllAsync(path, "change " + file);
        await _wt.RemoveWorktreeAsync(_repo.Path, path);
        return branch;
    }

    private IntegrationRequest Request(string jobId, params string[] branches) =>
        new(jobId, _repo.Path, "HEAD", _repo.InitialCommit, branches);

    private async Task<List<string>> EventTypesAsync(string jobId) =>
        (await _store.ReadJobAsync(jobId)).Select(e => e.Type).ToList();

    private async Task<string> GitAsync(params string[] args) => (await _repo.Git.RunCheckedAsync(_repo.Path, args)).Trim();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Merges_branches_in_order_into_the_integration_branch()
    {
        var jobId = NewJobId();
        var a = await BranchWithFileAsync("capataz/t-a", "a.txt", "a\n");
        var b = await BranchWithFileAsync("capataz/t-b", "b.txt", "b\n");
        var mainBefore = await GitAsync("rev-parse", "main");

        var outcome = await _integrator.IntegrateAsync(Request(jobId, a, b), CancellationToken.None);

        Assert.Equal(IntegrationStatus.Merged, outcome.Status);
        Assert.Equal(JobIntegrator.BranchName(jobId), outcome.Branch);
        Assert.Matches(@"^capataz/job-[0-9a-f]{8}/integration$", outcome.Branch);
        Assert.Empty(outcome.ConflictFiles);
        Assert.Equal(outcome.Commit, await GitAsync("rev-parse", outcome.Branch));
        // First parent chain: base <- merge a <- merge b.
        var parents = (await GitAsync("log", "--first-parent", "--format=%s", outcome.Branch)).Split('\n');
        Assert.Contains("capataz/t-a", parents[1]);
        Assert.Contains("capataz/t-b", parents[0]);
        Assert.Equal("a", await GitAsync("show", $"{outcome.Branch}:a.txt"));
        Assert.Equal("b", await GitAsync("show", $"{outcome.Branch}:b.txt"));

        Assert.Equal(mainBefore, await GitAsync("rev-parse", "main"));
        Assert.Equal("main", await GitAsync("rev-parse", "--abbrev-ref", "HEAD"));
        Assert.True(await _wt.BranchExistsAsync(_repo.Path, a));
        Assert.True(await _wt.BranchExistsAsync(_repo.Path, b));
        Assert.Empty(Build.WorktreesIn(_paths.WorktreesDirectory));
        Assert.Equal(["integration.started", "integration.merged"], await EventTypesAsync(jobId));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Conflict_is_reported_and_branch_stays_at_last_good_merge()
    {
        var jobId = NewJobId();
        var a = await BranchWithFileAsync("capataz/c-a", "a.txt", "a\n");
        var x = await BranchWithFileAsync("capataz/c-x", "same.txt", "x\n");
        var y = await BranchWithFileAsync("capataz/c-y", "same.txt", "y\n");

        var outcome = await _integrator.IntegrateAsync(Request(jobId, a, x, y), CancellationToken.None);

        Assert.Equal(IntegrationStatus.Conflict, outcome.Status);
        Assert.Equal(y, outcome.ConflictBranch);
        Assert.Equal(["same.txt"], outcome.ConflictFiles);
        Assert.Equal(outcome.Commit, await GitAsync("rev-parse", outcome.Branch));
        Assert.Equal("x", await GitAsync("show", $"{outcome.Branch}:same.txt"));
        Assert.Empty(Build.WorktreesIn(_paths.WorktreesDirectory));
        Assert.Equal(["integration.started", "integration.conflict"], await EventTypesAsync(jobId));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Clean_branches_are_integrated_without_a_worktree()
    {
        var jobId = NewJobId();
        var a = await BranchWithFileAsync("capataz/m-a", "a.txt", "a\n");
        var b = await BranchWithFileAsync("capataz/m-b", "b.txt", "b\n");
        // A file where the integration worktree would go: any "git worktree add" there fails.
        Directory.CreateDirectory(_paths.WorktreesDirectory);
        var blocker = Path.Combine(_paths.WorktreesDirectory, $"integ-{jobId[^8..]}");
        await File.WriteAllTextAsync(blocker, "");

        var outcome = await _integrator.IntegrateAsync(Request(jobId, a, b), CancellationToken.None);

        Assert.Equal(IntegrationStatus.Merged, outcome.Status);
        Assert.Equal(outcome.Commit, await GitAsync("rev-parse", outcome.Branch));
        Assert.Equal("a", await GitAsync("show", $"{outcome.Branch}:a.txt"));
        Assert.Equal("b", await GitAsync("show", $"{outcome.Branch}:b.txt"));
        Assert.True(File.Exists(blocker));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_conflict_is_reported_as_before()
    {
        var jobId = NewJobId();
        var x = await BranchWithFileAsync("capataz/n-x", "same.txt", "x\n");
        var y = await BranchWithFileAsync("capataz/n-y", "same.txt", "y\n");

        var outcome = await _integrator.IntegrateAsync(Request(jobId, x, y), CancellationToken.None);

        Assert.Equal(IntegrationStatus.Conflict, outcome.Status);
        Assert.Equal(y, outcome.ConflictBranch);
        Assert.Equal(["same.txt"], outcome.ConflictFiles);
        Assert.Equal(outcome.Commit, await GitAsync("rev-parse", outcome.Branch));
        Assert.Empty(Build.WorktreesIn(_paths.WorktreesDirectory));
        Assert.Equal(["integration.started", "integration.conflict"], await EventTypesAsync(jobId));
    }

    [Fact]
    public async Task Existing_integration_branch_is_not_overwritten()
    {
        var jobId = NewJobId();
        await GitAsync("branch", JobIntegrator.BranchName(jobId), _repo.InitialCommit);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _integrator.IntegrateAsync(Request(jobId), CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Cancellation_returns_cancelled_and_cleans_up()
    {
        var jobId = NewJobId();
        var a = await BranchWithFileAsync("capataz/k-a", "a.txt", "a\n");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var outcome = await _integrator.IntegrateAsync(Request(jobId, a), cts.Token);

        Assert.Equal(IntegrationStatus.Cancelled, outcome.Status);
        Assert.Empty(Build.WorktreesIn(_paths.WorktreesDirectory));
        Assert.Equal(await GitAsync("rev-parse", "main"), _repo.InitialCommit);
    }

    private JobVerifier MakeVerifier(int timeoutSeconds = 60, int tailLines = 60) =>
        new JobVerifier(new Verifier(_wt), _wt, _store,
            Options.Create(new CapatazOptions { Repair = new RepairOptions { JobVerifyTimeoutSeconds = timeoutSeconds, OutputTailLines = tailLines } }),
            _paths);

    [Fact]
    public async Task Verify_failure_reports_exit_code_and_output_tail()
    {
        var jobId = NewJobId();
        var result = await MakeVerifier(tailLines: 2).VerifyAsync(
            jobId, _repo.Path, _repo.InitialCommit, "echo one && echo two && echo three && exit 3", CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(3, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal(2, result.OutputTail.Count);
        Assert.Contains("three", result.OutputTail[^1]);

        var finished = (await _store.ReadJobAsync(jobId)).Single(e => e.Type == JobEventTypes.JobVerifyFinished);
        var payload = finished.GetPayload<JobVerifyFinished>();
        Assert.False(payload.Passed);
        Assert.Equal(3, payload.ExitCode);
        Assert.Equal(2, payload.OutputTail.Count);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Verify_times_out()
    {
        var jobId = NewJobId();
        var command = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";
        var result = await MakeVerifier(timeoutSeconds: 1).VerifyAsync(jobId, _repo.Path, _repo.InitialCommit, command, CancellationToken.None);

        Assert.False(result.Passed);
        Assert.True(result.TimedOut);
    }
}
