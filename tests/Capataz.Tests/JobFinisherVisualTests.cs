using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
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

    [Fact]
    public async Task A_tested_job_whose_text_nobody_reviewed_is_not_merged_on_its_own()
    {
        var projects = new ProjectStore(_paths, _worktrees);
        await projects.SaveAutoMergeAsync(_repo.Path, true);

        // There is no provider for the text critic here.
        var events = await RunJobAsync("general", "git --version", projects);

        var merge = Assert.Single(events, e => e.Type == JobEventTypes.JobAutoMerge).GetPayload<JobAutoMerged>();
        Assert.Equal((MergeStatuses.Skipped, "Not merged: the text was not verified."), (merge.Status, merge.Message));
    }

    [Fact]
    public async Task A_visual_repair_that_ends_up_breaking_the_test_command_is_undone_and_the_accepted_commit_is_delivered_unverified()
    {
        _visual.Findings = [new CriticFinding("blocking", "legibility", "glued words")];
        // The visual repair breaks a stage; the repair of the stage breaks the tests; that one cannot be repaired.
        _repair.Handler = request => request.Kind switch
        {
            RepairKind.VisualFeedback => FakeRepairEngine.Success(CommitOn(request, "bad-stage.txt")),
            RepairKind.CheckFindings => FakeRepairEngine.Success(CommitOn(request, "bad-test.txt", remove: "bad-stage.txt")),
            _ => FakeRepairEngine.Failure(),
        };
        var stages = new PassingStages
        {
            Fails = commit => _worktrees.ChangedFilesAsync(_repo.Path, _repo.InitialCommit, commit).GetAwaiter().GetResult()
                .Contains("bad-stage.txt"),
            Still = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0],
        };

        var events = await RunJobAsync("motion", $"git diff --quiet {_repo.InitialCommit} HEAD -- bad-test.txt", stages: stages);

        Assert.Equal([RepairKind.VisualFeedback, RepairKind.CheckFindings, RepairKind.IntegrationTest], _repair.Calls.Select(c => c.Kind));
        Assert.Equal([true, false, true],
            events.Where(e => e.Type == JobEventTypes.JobVerifyFinished).Select(e => e.GetPayload<JobVerifyFinished>().Passed));
        var accepted = events.First(e => e.Type == JobEventTypes.IntegrationMerged).GetPayload<IntegrationMerged>().Commit;
        var completed = Assert.Single(events, e => e.Type == JobEventTypes.JobCompleted).GetPayload<JobCompleted>();
        Assert.Equal(accepted, completed.IntegrationCommit);
        Assert.Equal(accepted, await _worktrees.BranchTipAsync(_repo.Path, completed.IntegrationBranch!));
        // Whoever takes the newest of each sees the accepted commit, not the discarded ones.
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        Assert.True(state.Unverified);
        var stage = Assert.Single(state.Checks);
        Assert.True(stage.Passed);
        Assert.Equal(["stills", "visual"], state.Artifacts.Select(a => a.Stage));
        Assert.Equal(stage.Artifacts!, state.Artifacts.Where(a => a.Stage == "stills").Select(a => a.Id));
        Assert.Equal(accepted, events.Last(e => e.Type == JobEventTypes.JobVerifyStarted).GetPayload<JobVerifyStarted>().Commit);
        Assert.True(events.Last(e => e.Type == JobEventTypes.JobVerifyFinished).GetPayload<JobVerifyFinished>().Reused);
        Assert.Equal(new RepairUndone(accepted, 2), Assert.Single(events, e => e.Type == JobEventTypes.RepairUndone).GetPayload<RepairUndone>());
    }

    [Fact]
    public async Task What_a_repair_of_the_code_critic_left_is_looked_at_before_it_is_delivered()
    {
        _repair.Handler = request => FakeRepairEngine.Success(CommitOn(request, "b.txt"));

        var events = await RunJobAsync("motion", critic: new OnceBlockingCritic());

        Assert.Equal([RepairKind.CriticFeedback], _repair.Calls.Select(c => c.Kind));
        var delivered = Assert.Single(events, e => e.Type == JobEventTypes.JobCompleted).GetPayload<JobCompleted>().IntegrationCommit;
        var looked = events.Where(e => e.Type == JobEventTypes.VisualStarted).Select(e => e.GetPayload<VisualStarted>().Commit).ToList();
        Assert.Equal(2, looked.Count);
        Assert.Equal(delivered, looked[1]);
        Assert.NotEqual(looked[0], looked[1]);
    }

    [Fact]
    public async Task A_finding_repair_that_edits_an_existing_test_is_tested_as_in_the_base_and_with_its_own_tests()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "ExistingTests.cs"), "original\n");
        await _repo.Git.RunCheckedAsync(_repo.Path, ["add", "-A"]);
        await _repo.Git.RunCheckedAsync(_repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base"]);
        var baseCommit = (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-parse", "HEAD"])).Trim();
        _repair.Handler = request => request.Kind == RepairKind.CheckFindings
            ? FakeRepairEngine.Success(CommitOn(request, "ExistingTests.cs"))
            : FakeRepairEngine.Failure();
        var stages = new PassingStages
        {
            Fails = commit => !_worktrees.ChangedFilesAsync(_repo.Path, baseCommit, commit).GetAwaiter().GetResult().Contains("ExistingTests.cs"),
        };

        var events = await RunJobAsync("motion",
            OperatingSystem.IsWindows() ? "findstr /c:original ExistingTests.cs" : "grep -q original ExistingTests.cs",
            stages: stages, baseCommit: baseCommit);

        // The worker's commit; the repaired one with the test restored; the same with the test as the repair left it.
        Assert.Equal([true, true, false],
            events.Where(e => e.Type == JobEventTypes.JobVerifyFinished).Select(e => e.GetPayload<JobVerifyFinished>().Passed));
        Assert.Equal([RepairKind.CheckFindings, RepairKind.IntegrationTest], _repair.Calls.Select(c => c.Kind));
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobCompleted);
    }

    /// <summary>What a repair leaves: a commit on the branch, and no worktree.</summary>
    private string CommitOn(RepairRequest request, string file, string? remove = null) => Task.Run(async () =>
    {
        var path = Path.Combine(_data.Path, "repair-" + file);
        await _worktrees.CreateWorktreeOnBranchAsync(_repo.Path, path, request.Branch);
        await File.WriteAllTextAsync(Path.Combine(path, file), "x\n");
        if (remove is not null)
            File.Delete(Path.Combine(path, remove));
        var commit = await _worktrees.CommitAllAsync(path, "repair");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, path);
        await _store.AppendAsync(request.JobId, JobEventTypes.RepairFinished,
            new RepairFinished("integration", 1, 1, true, "fake", null, null, 1, null), new EventScope(request.JobId, null));
        return commit!.Commit;
    }).GetAwaiter().GetResult();

    private async Task<List<TaskEvent>> RunJobAsync(
        string kind, string? testCommand = null, ProjectStore? projects = null, PassingStages? stages = null, string? baseCommit = null,
        IDiffCritic? critic = null)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(_repo.Path, "Build the thing", null, null, ["fake"], "HEAD", baseCommit ?? _repo.InitialCommit, false, Kind: kind)
            { TestCommand = testCommand };
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));

        // The programs a motion job needs are not expected on the machine of the tests.
        var options = Options.Create(new CapatazOptions { ValidateCommands = false, Critic = { AutoRepairBlocking = critic is not null } });
        stages ??= new PassingStages();
        var runner = Build.JobRunner(
            new FakeLead().Enqueue(new Plan([new Subtask("A", "Title", "Do it", ["a.txt"], [], "done", "fake")])),
            Build.JobScheduler(new OneFileSubtaskRunner(this), _store, _repair, paths: _paths),
            _store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(_worktrees, _paths, _store),
            new JobVerifier(new Verifier(_worktrees), _worktrees, _store, options, _paths),
            _repair, _worktrees, _paths, critic: critic ?? new SilentCritic(),
            checks: Build.CheckPipeline(_store, _paths, _worktrees, options, source: stages, runner: stages),
            stageRunner: stages, visualCritic: _visual, sheet: Build.ContactSheet(options, new FakeFfmpeg()),
            merger: projects is null ? null : new BranchMerger(new GitClient()), projects: projects);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        return [.. (await _store.ReadJobAsync(jobId)).Where(e => e.TaskId == jobId)];
    }

    /// <summary>One integration stage, which passes unless told otherwise; no final stage.</summary>
    private sealed class PassingStages : IStageSource, IStageRunner
    {
        public Func<string, bool> Fails { get; init; } = _ => false;

        /// <summary>When set, the image the stage leaves for the visual critic.</summary>
        public byte[]? Still { get; init; }

        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) =>
            Task.FromResult<IReadOnlyList<CheckStage>>([new(Still is null ? "lint" : "stills", "lint", "integration", Collect: Still is null ? null : ["out/*.png"])]);

        public async Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct)
        {
            if (Still is not null && afterRun is not null)
            {
                using var worktree = new TempDir("capataz-finisher-stage");
                Directory.CreateDirectory(Path.Combine(worktree.Path, "out"));
                await File.WriteAllBytesAsync(Path.Combine(worktree.Path, "out", "still.png"), Still, ct);
                await afterRun(worktree.Path, ct);
            }

            var failed = Fails(commit);
            return new StageRun(!failed, failed ? 1 : 0, false, false, TimeSpan.Zero, "", failed ? ["broken"] : []);
        }

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    /// <summary>A provider is there; without findings it gives no review.</summary>
    private sealed class AvailableCritic : IVisualCritic
    {
        public int Chosen { get; private set; }

        public IReadOnlyList<CriticFinding> Findings { get; set; } = [];

        public (string Provider, string? Model)? Choose()
        {
            Chosen++;
            return ("fake", null);
        }

        public Task<CriticVerdict> ReviewAsync(VisualRequest request, CancellationToken ct) =>
            Task.FromResult(Findings.Count == 0
                ? new CriticVerdict(null, null, null, "not asked in this test")
                : new CriticVerdict(new CriticReview(false, "seen", Findings, "fake", 1, null, null), "fake", null, null));
    }

    /// <summary>Writes the sheet ffmpeg would: its path is the last argument.</summary>
    private sealed class FakeFfmpeg : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            await File.WriteAllBytesAsync(arguments[^1], [1], ct);
            return new CommandResult(0, false, false, TimeSpan.Zero, "", "");
        }
    }

    private sealed class SilentCritic : IDiffCritic
    {
        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct) =>
            Task.FromResult<CriticReview?>(null);
    }

    private sealed class OnceBlockingCritic : IDiffCritic
    {
        private int _asked;

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct) =>
            Task.FromResult<CriticReview?>(_asked++ == 0
                ? new CriticReview(false, "missing", [new CriticFinding("blocking", "a.txt", "a requirement is missing")], "fake", 1)
                : new CriticReview(true, "ok", [], "fake", 1));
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
