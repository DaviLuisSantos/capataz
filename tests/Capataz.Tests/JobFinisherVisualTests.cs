using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Where the visual step sits in the end of a job, with a real git repo and fake stage and critic seams.</summary>
[Trait("Category", "Slow")]
public sealed class JobFinisherVisualTests : IAsyncLifetime
{
    private readonly TempDir _data = new("capataz-finisher-visual");
    private readonly FakeRepairEngine _repair = new();
    private readonly AvailableCritic _visual = new();
    private TempGitRepo _repo = null!;
    private DataPaths _paths = null!;
    private WorktreeManager _worktrees = null!;
    private IEventStore _store = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _paths = new DataPaths(_data.Path);
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        _worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_code_job_finishes_with_no_visual_event()
    {
        var events = await RunJobAsync("code");

        Assert.Contains(events, e => e.Type == JobEventTypes.JobCompleted);
        Assert.DoesNotContain(events, e => e.Type.StartsWith("visual.", StringComparison.Ordinal));
        Assert.Equal(0, _visual.Chosen);
    }

    [Fact]
    public async Task The_visual_step_runs_after_the_checks_and_before_the_review()
    {
        var events = await RunJobAsync("motion");

        Assert.Equal(
            [JobEventTypes.CheckStarted, JobEventTypes.CheckFinished, JobEventTypes.VisualStarted, JobEventTypes.VisualFinished,
                JobEventTypes.CriticStarted, JobEventTypes.CriticFinished, JobEventTypes.JobCompleted],
            events.Select(e => e.Type).SkipWhile(t => t != JobEventTypes.CheckStarted));
        Assert.Empty(_repair.Calls);
    }

    [Fact]
    public async Task A_tested_job_whose_visuals_were_not_verified_is_not_merged_on_its_own()
    {
        var projects = new ProjectStore(_paths, _worktrees);
        await projects.SaveAutoMergeAsync(_repo.Path, true);

        var events = await RunJobAsync("motion", "git --version", projects);

        var merge = Assert.Single(events, e => e.Type == JobEventTypes.JobAutoMerge).GetPayload<JobAutoMerged>();
        Assert.Equal(MergeStatuses.Skipped, merge.Status);
        Assert.Contains("the visuals were not verified", merge.Message);
    }

    private async Task<List<TaskEvent>> RunJobAsync(string kind, string? testCommand = null, ProjectStore? projects = null)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(_repo.Path, "Build the thing", null, null, ["fake"], "HEAD", _repo.InitialCommit, false, Kind: kind)
            { TestCommand = testCommand };
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));

        // The programs a motion job needs are not expected on the machine of the tests.
        var options = Options.Create(new CapatazOptions { ValidateCommands = false });
        var stages = new PassingStages();
        var runner = Build.JobRunner(
            new FakeLead().Enqueue(new Plan([new Subtask("A", "Title", "Do it", ["a.txt"], [], "done", "fake")])),
            Build.JobScheduler(new OneFileSubtaskRunner(this), _store, _repair, paths: _paths),
            _store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(_worktrees, _paths, _store),
            new JobVerifier(new Verifier(_worktrees), _worktrees, _store, options, _paths),
            _repair, _worktrees, _paths, critic: new SilentCritic(),
            checks: Build.CheckPipeline(_store, _paths, _worktrees, options, source: stages, runner: stages),
            stageRunner: stages, visualCritic: _visual,
            merger: projects is null ? null : new BranchMerger(new GitClient()), projects: projects);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        return [.. (await _store.ReadJobAsync(jobId)).Where(e => e.TaskId == jobId)];
    }

    /// <summary>One integration stage that always passes; no final stage.</summary>
    private sealed class PassingStages : IStageSource, IStageRunner
    {
        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) =>
            Task.FromResult<IReadOnlyList<CheckStage>>([new("lint", "lint", "integration")]);

        public Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct) =>
            Task.FromResult(new StageRun(true, 0, false, false, TimeSpan.Zero, "", []));

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    /// <summary>A provider is there, but the stages kept no still to review.</summary>
    private sealed class AvailableCritic : IVisualCritic
    {
        public int Chosen { get; private set; }

        public (string Provider, string? Model)? Choose()
        {
            Chosen++;
            return ("fake", null);
        }

        public Task<VisualVerdict> ReviewAsync(VisualRequest request, CancellationToken ct) =>
            Task.FromResult(new VisualVerdict(null, null, null, "not asked in this test"));
    }

    private sealed class SilentCritic : IDiffCritic
    {
        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct) =>
            Task.FromResult<CriticReview?>(null);
    }

    /// <summary>Creates the subtask's branch from the base commit with one new file.</summary>
    private sealed class OneFileSubtaskRunner(JobFinisherVisualTests owner) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var path = Path.Combine(owner._data.Path, "sub-" + request.Subtask.Id);
            await owner._worktrees.CreateBranchWorktreeAsync(request.RepoPath, path, request.Branch, request.BaseCommit, ct);
            await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "a\n", ct);
            var commit = await owner._worktrees.CommitAllAsync(path, "add a.txt", ct);
            await owner._worktrees.RemoveWorktreeAsync(request.RepoPath, path, ct);
            return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, true, null, commit?.Commit);
        }
    }
}
