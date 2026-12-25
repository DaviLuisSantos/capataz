using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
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

/// <summary>Where the stages of a job's kind sit in the end of a job, with a real git repo and fake stage seams.</summary>
[Trait("Category", "Slow")]
public sealed class JobFinisherChecksTests : IAsyncLifetime
{
    private readonly TempDir _data = new("capataz-finisher-checks");
    private readonly FakeRepairEngine _repair = new();
    private readonly CountingCritic _critic = new();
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
    public async Task A_code_job_finishes_with_the_same_events_as_before()
    {
        var events = await RunJobAsync("code");

        Assert.Equal(
            [JobEventTypes.IntegrationStarted, JobEventTypes.IntegrationMerged, JobEventTypes.CriticStarted,
                JobEventTypes.CriticFinished, JobEventTypes.JobCompleted],
            events.Select(e => e.Type).SkipWhile(t => t != JobEventTypes.IntegrationStarted));
        Assert.DoesNotContain(events, e => e.Type.StartsWith("check.", StringComparison.Ordinal));
        Assert.Empty(_repair.Calls);
    }

    [Fact]
    public async Task A_job_whose_checks_cannot_be_repaired_fails_before_the_review()
    {
        var events = await RunJobAsync("motion");

        Assert.Equal(RepairKind.CheckFindings, Assert.Single(_repair.Calls).Kind);
        Assert.Equal(0, _critic.Calls);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobCompleted);
        var failed = Assert.Single(events, e => e.Type == JobEventTypes.JobFailed).GetPayload<JobFailed>();
        Assert.Equal(JobRunner.NeedsHuman, failed.FailureKind);
        Assert.Contains(events, e => e.Type == JobEventTypes.CheckFinished);
    }

    [Fact]
    public async Task A_plan_that_makes_a_voice_stops_before_any_worker_on_a_machine_that_has_none()
    {
        var events = await RunJobAsync("motion", "A video about compost", new NoVoice(), "narration/script.md");

        var failed = Assert.Single(events, e => e.Type == JobEventTypes.JobFailed).GetPayload<JobFailed>();
        Assert.Contains("this machine is missing the Python packages kokoro-onnx and soundfile. Run: pip install kokoro-onnx soundfile", failed.Reason);
        Assert.Equal("narration_voice_missing", failed.FailureKind);
        Assert.Empty(_repair.Calls);
        Assert.Contains(events, e => e.Type == JobEventTypes.PlanCreated);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.SubtaskClaimed);
    }

    [Fact]
    public async Task The_words_of_a_request_stop_nothing_when_the_plan_makes_no_voice()
    {
        var events = await RunJobAsync("motion", """
            Vídeo mudo: a narração eu gravo depois
            Leave room for a voiceover I will record
            Use a narração do arquivo audio/narracao.mp3
            Anúncio do curso de narração, com trilha
            Promo of our text-to-speech app, music only
            The text narrates the story on screen, silent
            """, new NoVoice());

        Assert.Contains(events, e => e.Type == JobEventTypes.SubtaskClaimed);
    }

    [Fact]
    public async Task What_passed_is_delivered_as_partial_and_waits_for_the_user_when_the_option_is_on()
    {
        var projects = new ProjectStore(_paths, _worktrees);
        await projects.SaveAutoMergeAsync(_repo.Path, true);

        var events = await RunJobAsync("code", projects: projects, alsoFails: "B", partial: true);

        var completed = Assert.Single(events, e => e.Type == JobEventTypes.JobCompleted).GetPayload<JobCompleted>();
        Assert.Equal(["A"], completed.CompletedSubtasks);
        Assert.Equal(["B"], completed.Missing);
        Assert.NotNull(completed.IntegrationCommit);
        Assert.Contains("the delivery is partial",
            Assert.Single(events, e => e.Type == JobEventTypes.JobAutoMerge).GetPayload<JobAutoMerged>().Message);
        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);
        Assert.Equal((JobStatus.Completed, "B: Title"), (state.Status, state.Partial));
        // Neither the critic nor a repair is asked for what failed.
        Assert.Contains("- Title", _critic.Last!.Prompt);
    }

    [Fact]
    public async Task A_job_with_a_failed_subtask_still_fails_when_the_option_is_off()
    {
        var events = await RunJobAsync("code", alsoFails: "B");

        Assert.DoesNotContain(events, e => e.Type is JobEventTypes.JobCompleted or JobEventTypes.IntegrationStarted);
        Assert.Equal(["A"], Assert.Single(events, e => e.Type == JobEventTypes.JobFailed).GetPayload<JobFailed>().CompletedSubtasks);
    }

    [Fact]
    public async Task A_job_of_the_github_loop_is_never_merged_by_itself()
    {
        var projects = new ProjectStore(_paths, _worktrees);
        await projects.SaveAutoMergeAsync(_repo.Path, true);

        var events = await RunJobAsync("code", projects: projects, origin: new JobOrigin("api", PrWatcher.Source));

        var merge = Assert.Single(events, e => e.Type == JobEventTypes.JobAutoMerge).GetPayload<JobAutoMerged>();
        Assert.Equal((MergeStatuses.Skipped, "Not merged: the GitHub loop started this job."), (merge.Status, merge.Message));
    }

    private sealed class NoVoice : Capataz.Core.Processes.ICommandRunner
    {
        public Task<Capataz.Core.Processes.CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct) => Task.FromResult(new Capataz.Core.Processes.CommandResult(3, false, false, TimeSpan.Zero, "", ""));
    }

    private async Task<List<TaskEvent>> RunJobAsync(string kind, string prompt = "Build the thing", Capataz.Core.Processes.ICommandRunner? commands = null, string file = "a.txt",
        ProjectStore? projects = null, string? alsoFails = null, bool partial = false,
        JobOrigin? origin = null)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(_repo.Path, prompt, projects is null ? null : "git --version", null, ["fake"], "HEAD", _repo.InitialCommit, false, Kind: kind, Origin: origin);
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));

        // The programs a motion job needs are not expected on the machine of the tests.
        var settings = new CapatazOptions { ValidateCommands = commands is not null };
        settings.Swarm.PartialDelivery = partial;
        (settings.Media.FfprobePath, settings.Media.FfmpegPath) = ("git", "git");
        var options = Options.Create(settings);
        var stages = new FailingStages();
        var runner = Build.JobRunner(
            new FakeLead().Enqueue(new Plan([.. new[] { "A", alsoFails }.OfType<string>()
                .Select(id => new Subtask(id, "Title", "Do it", id == "A" ? [file] : [$"{id}.txt"], [], "done", "fake"))])),
            Build.JobScheduler(new OneFileSubtaskRunner(this, alsoFails), _store, _repair, paths: _paths),
            _store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(_worktrees, _paths, _store),
            new JobVerifier(new Verifier(_worktrees), _worktrees, _store, options, _paths),
            _repair, _worktrees, _paths, critic: _critic,
            checks: Build.CheckPipeline(_store, _paths, _worktrees, options, source: stages, runner: stages),
            stageRunner: stages, commands: commands, merger: projects is null ? null : new BranchMerger(_repo.Git), projects: projects);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);
        return [.. (await _store.ReadJobAsync(jobId)).Where(e => e.TaskId == jobId)];
    }

    /// <summary>One integration stage that always fails; no final stage.</summary>
    private sealed class FailingStages : IStageSource, IStageRunner
    {
        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) =>
            Task.FromResult<IReadOnlyList<CheckStage>>([new("lint", "lint", "integration")]);

        public Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct) =>
            Task.FromResult(new StageRun(false, 1, false, false, TimeSpan.Zero, "", ["broken"]));

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    private sealed class CountingCritic : IDiffCritic
    {
        public int Calls { get; private set; }
        public CriticRequest? Last { get; private set; }

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            Calls++;
            Last = request;
            return Task.FromResult<CriticReview?>(null);
        }
    }

    /// <summary>Creates the subtask's branch from the base commit with one new file.</summary>
    private sealed class OneFileSubtaskRunner(JobFinisherChecksTests owner, string? fails) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            if (request.Subtask.Id == fails)
                return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, false, "Unknown worker", null);
            var path = Path.Combine(owner._data.Path, "sub-" + request.Subtask.Id);
            await owner._worktrees.CreateBranchWorktreeAsync(request.RepoPath, path, request.Branch, request.BaseCommit, ct);
            await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "a\n", ct);
            var commit = await owner._worktrees.CommitAllAsync(path, "add a.txt", ct);
            await owner._worktrees.RemoveWorktreeAsync(request.RepoPath, path, ct);
            return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, true, null, commit?.Commit);
        }
    }
}
