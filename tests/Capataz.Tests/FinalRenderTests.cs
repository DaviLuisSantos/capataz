using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class FinalRenderTests : IDisposable
{
    private readonly TempDir _data = new("capataz-final-render");

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task A_job_without_a_final_stage_renders_nothing()
    {
        var setup = await SetupAsync(new CheckStage("lint", "lint", "subtask"));

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Equal("c1", result.Commit);
        Assert.Empty(setup.Runner.Commits);
        Assert.Empty(await setup.EventsAsync());
    }

    [Fact]
    public async Task The_final_stage_runs_once_for_the_same_commit()
    {
        var setup = await SetupAsync(RenderStage);

        var first = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);
        var second = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Equal("c1", first.Commit);
        Assert.Equal("c1", second.Commit);
        Assert.Equal(["c1"], setup.Runner.Commits);
        Assert.Empty(setup.Repairs);
    }

    [Fact]
    public async Task A_blocking_media_finding_is_repaired_and_rendered_once_more()
    {
        var setup = await SetupAsync(RenderStage);
        setup.Commands.Durations = new Queue<double>([1, 2]);

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Equal("c2", result.Commit);
        Assert.Equal(["c1", "c2"], setup.Runner.Commits);
        var request = Assert.Single(setup.Repairs);
        Assert.Equal(RepairKind.CheckFindings, request.Kind);
        Assert.StartsWith("[duration]", Assert.Single(request.FailureOutputTail));
        var media = (await setup.EventsAsync())
            .Where(e => e.Type == JobEventTypes.CheckFinished)
            .Select(e => e.GetPayload<CheckFinished>())
            .Where(c => c.Stage == "media");
        Assert.Equal([false, true], media.Select(c => c.Passed));
    }

    [Fact]
    public async Task A_video_that_is_only_too_quiet_is_leveled_without_a_repair()
    {
        var setup = await SetupAsync(RenderStage);
        setup.Commands.Loudness = -21.5;

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Equal("c1", result.Commit);
        Assert.Empty(setup.Repairs);
        var events = await setup.EventsAsync();
        var videos = events.Where(e => e.Type == JobEventTypes.ArtifactStored).Select(e => e.GetPayload<ArtifactStored>()).ToList();
        Assert.Equal([1, 2], videos.Select(v => v.Version));
        Assert.Equal(videos[0].Name, videos[1].Name);
        var media = events.Where(e => e.Type == JobEventTypes.CheckFinished).Select(e => e.GetPayload<CheckFinished>()).Last();
        Assert.Empty(media.Findings);
        Assert.Equal([videos[1].Id], media.Artifacts);
    }

    [Fact]
    public async Task A_repaired_commit_that_breaks_the_test_command_is_not_delivered()
    {
        var setup = await SetupAsync(RenderStage, testsPass: false);
        setup.Commands.Durations = new Queue<double>([1, 2]);

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Null(result.Commit);
        Assert.Equal("integration tests failed and could not be repaired", result.FailureDetail);
        Assert.Equal(["1 failed"], result.LastOutput);
    }

    [Fact]
    public async Task A_repair_that_renders_worse_is_taken_off_the_branch_with_what_it_left()
    {
        var setup = await SetupAsync(RenderStage);
        setup.Commands.Durations = new Queue<double>([1]);
        setup.Runner.FailsAt = "c2";

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Null(result.Commit);
        Assert.StartsWith("[duration]", Assert.Single(result.LastOutput));
        Assert.Equal([("c1", "c2")], setup.RolledBack);
        var events = await setup.EventsAsync();
        var videos = events.Where(e => e.Type == JobEventTypes.ArtifactStored).Select(e => e.GetPayload<ArtifactStored>().Id).ToList();
        Assert.Equal(videos[1], Assert.Single(events, e => e.Type == JobEventTypes.ArtifactPruned).GetPayload<ArtifactPruned>().Id);
        Assert.Equal(["render", "media"], events.TakeLast(2).Select(e => e.GetPayload<CheckFinished>().Stage));
    }

    [Fact]
    public async Task A_cancelled_render_writes_nothing_more()
    {
        var setup = await SetupAsync(RenderStage);
        using var cts = new CancellationTokenSource();
        setup.Commands.OnRun = cts.Cancel;

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", cts.Token);

        Assert.True(result.Cancelled);
        Assert.Null(result.Commit);
        Assert.Empty(setup.Repairs);
        var finished = Assert.Single(await setup.EventsAsync(), e => e.Type == JobEventTypes.CheckFinished);
        Assert.Equal("render", finished.GetPayload<CheckFinished>().Stage);
    }

    [Fact]
    public async Task A_cancel_while_the_repaired_commit_is_inspected_puts_the_branch_back()
    {
        var setup = await SetupAsync(RenderStage);
        setup.Commands.Durations = new Queue<double>([1]);
        using var cts = new CancellationTokenSource();
        setup.Commands.OnRun = () =>
        {
            if (setup.Repairs.Count > 0)
                cts.Cancel();
        };

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal([("c1", null)], setup.RolledBack);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_video_rendered_without_sound_is_refused_only_when_the_job_made_its_voice(bool spoke)
    {
        var setup = await SetupAsync(RenderStage, prompt: "Silent video: I will record the narration later");
        if (spoke)
            await setup.Store.AppendAsync(setup.Delivery.JobId, JobEventTypes.ContractPrepared, new ContractPrepared(4, 1, "c1"),
                new EventScope(setup.Delivery.JobId, null));

        var result = await setup.Render.RunAsync(setup.Delivery, "branch", "c1", CancellationToken.None);

        Assert.Equal(spoke ? null : "c1", result.Commit);
        if (spoke)
            Assert.Contains(Assert.Single(setup.Repairs).FailureOutputTail, line => line.Contains("no_audio"));
    }

    [Fact]
    public async Task JobFinisher_rereviews_when_final_render_repairs_the_commit()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (events, critic, repairedCommit) = await RunThroughJobFinisherAsync(repo, repairFinalRender: true);

        Assert.Equal(2, critic.Requests.Count);
        Assert.Contains("fixed.txt", critic.Requests[1].Diff);
        var reviews = events.Where(e => e.Type == JobEventTypes.CriticFinished)
            .Select(e => e.GetPayload<CriticFinished>().Review.Approved)
            .ToList();
        Assert.Equal([true, false], reviews);
        var completed = events.Single(e => e.Type == JobEventTypes.JobCompleted).GetPayload<JobCompleted>();
        Assert.Equal(repairedCommit, completed.IntegrationCommit);
    }

    [Fact]
    public async Task JobFinisher_does_not_rereview_when_final_render_keeps_the_same_commit()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (events, critic, _) = await RunThroughJobFinisherAsync(repo, repairFinalRender: false);

        Assert.Single(critic.Requests);
        Assert.Single(events, e => e.Type == JobEventTypes.CriticFinished);
        Assert.Single(events, e => e.Type == JobEventTypes.JobCompleted);
    }

    [Fact]
    public async Task A_repair_the_critic_asked_for_passes_the_stages_again_and_the_critic_knows_what_passed()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var (events, critic, repairedCommit) = await RunThroughJobFinisherAsync(repo, repairFinalRender: false, repairReview: true);

        Assert.Equal(2, events.Count(e => e.Type == JobEventTypes.CheckFinished && e.GetPayload<CheckFinished>().Stage == "types"));
        Assert.Equal(2, critic.Requests.Count);
        Assert.All(critic.Requests, r => Assert.Equal(["types"], r.PassedChecks));
        Assert.Contains("passed: types.", DiffCritic.BuildPrompt(critic.Requests[0], 24000));
        var completed = events.Single(e => e.Type == JobEventTypes.JobCompleted).GetPayload<JobCompleted>();
        Assert.Equal(repairedCommit, completed.IntegrationCommit);
    }

    [Fact]
    public async Task Final_render_on_an_adopted_folder_syncs_large_files_into_the_worktree()
    {
        using var folder = new TempDir("capataz-final-adopted");
        var mediaDir = Path.Combine(folder.Path, "media");
        Directory.CreateDirectory(mediaDir);
        File.WriteAllText(Path.Combine(mediaDir, "bg.bin"), new string('x', 1_100_000));

        var paths = new DataPaths(Path.Combine(_data.Path, "adopted-data"));
        var options = Options.Create(new CapatazOptions { PlainFolders = new PlainFolderOptions { MaxTrackedFileMb = 1 } });
        var git = new GitClient();
        var worktrees = new WorktreeManager(git, Build.Reaper());
        var adopted = await new FolderAdoption(git, worktrees, paths, options).AdoptAsync(folder.Path, [], CancellationToken.None);

        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        try
        {
            await using (var context = await factory.CreateDbContextAsync())
                await TestDb.MigrateAsync(context);
            var store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
            var stageRunner = new VerifierStageRunner(new Verifier(worktrees), worktrees, paths);
            var checkCommand = OperatingSystem.IsWindows()
                ? "if exist media\\bg.bin (exit 0) else (exit 1)"
                : "test -f media/bg.bin";
            var pipeline = new CheckPipeline(new NoKinds(), new OneStage(new CheckStage("render", checkCommand, "final")),
                stageRunner, Build.ArtifactCollector(paths, store, options), store,
                Build.FactualAudit(store, paths, stageRunner, options),
                Build.BrowserCheckStep(store, paths, stageRunner, options), options);
            var render = new FinalRender(pipeline, new MediaProbe(new FakeCommands(), options),
                Build.ArtifactStore(paths, store, options), stageRunner, store,
                new BranchRepairs(
                    (_, _) => throw new InvalidOperationException("No repair expected."),
                    (_, _, _) => Task.FromResult<VerificationResult?>(null),
                    (_, _, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                    (_, _, _, _) => Task.FromResult(true)),
                new RepairUndo(store, Build.ArtifactStore(paths, store), (_, _, _, r) => Task.FromResult(r)),
                options);
            var job = new JobCreated(folder.Path, "render", null, null, [], "HEAD", adopted.Commit, false, Kind: "motion");

            var result = await render.RunAsync(new JobDelivery("job", job, [], "render", "fake"), "branch", adopted.Commit, CancellationToken.None);

            Assert.Equal(adopted.Commit, result.Commit);
            Assert.False(result.Cancelled);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private async Task<(IReadOnlyList<TaskEvent> Events, RecordingDiffCritic Critic, string? RepairedCommit)> RunThroughJobFinisherAsync(
        TempGitRepo repo, bool repairFinalRender, bool repairReview = false)
    {
        var paths = new DataPaths(Path.Combine(_data.Path, "finisher-" + Guid.NewGuid().ToString("N")[..8]));
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        try
        {
            await using (var context = await factory.CreateDbContextAsync())
                await TestDb.MigrateAsync(context);
            var store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
            var worktrees = new WorktreeManager(repo.Git, Build.Reaper());
            var capatazOptions = new CapatazOptions
            {
                ValidateCommands = false,
                SpeculativeReview = false,
            };
            capatazOptions.Critic.Enabled = true;
            capatazOptions.Critic.AutoRepairBlocking = repairReview;
            var options = Options.Create(capatazOptions);

            var stageRunner = new FakeStageRunner(paths.Root);
            var commands = new FakeCommands
            {
                Durations = repairFinalRender ? new Queue<double>([1, 2]) : new Queue<double>([2]),
            };
            var pipeline = new CheckPipeline(new NoKinds(),
                new OneStage(repairReview ? new CheckStage("types", "types", "integration") : RenderStage), stageRunner,
                Build.ArtifactCollector(paths, store, options), store,
                Build.FactualAudit(store, paths, stageRunner, options),
                Build.BrowserCheckStep(store, paths, stageRunner, options), options);

            string? repairedCommit = null;
            var repairEngine = new BranchCommitRepairEngine(worktrees, paths.Root, commit => repairedCommit = commit);
            var critic = new RecordingDiffCritic(repairReview
                ? new Queue<CriticReview>([new CriticReview(false, "off by 16 px", [new CriticFinding("blocking", "a.txt", "wrong place")], "fake-critic", 5)])
                : new Queue<CriticReview>([
                new CriticReview(true, "first ok", [], "fake-critic", 5),
                new CriticReview(false, "repaired needs attention", [new CriticFinding("blocking", "fixed.txt", "check fix")], "fake-critic", 5),
            ]));
            var lead = new FakeLead().Enqueue(new Plan([new Subtask("A", "Scene A", "Write a.txt", ["a.txt"], [], "done", "fake")]));
            var scheduler = Build.JobScheduler(
                new SingleFileSubtaskRunner(worktrees, paths.Root), store, repairEngine,
                worktrees: worktrees, options: options, paths: paths, kinds: new NoKinds());
            var runner = Build.JobRunner(
                lead, scheduler, store, options, NullLogger<JobRunner>.Instance,
                new JobIntegrator(worktrees, paths, store),
                new JobVerifier(new Verifier(worktrees), worktrees, store, options, paths),
                repairEngine, worktrees, paths,
                critic: critic,
                checks: pipeline,
                probe: new MediaProbe(commands, options),
                artifacts: Build.ArtifactStore(paths, store, options),
                stageRunner: stageRunner,
                kinds: new NoKinds());

            var jobId = Guid.CreateVersion7().ToString("N");
            var job = new JobCreated(repo.Path, "Build video", null, null, ["fake"], "HEAD", repo.InitialCommit, false, Kind: "motion");
            await store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));

            await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);
            var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None);
            return (events, critic, repairedCommit);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed class RecordingDiffCritic(Queue<CriticReview> reviews) : IDiffCritic
    {
        public List<CriticRequest> Requests { get; } = [];

        public Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var next = reviews.Count > 0 ? reviews.Dequeue() : new CriticReview(true, "ok", [], "fake-critic", 1);
            return Task.FromResult<CriticReview?>(next);
        }
    }

    private sealed class SingleFileSubtaskRunner(WorktreeManager worktrees, string root) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var path = Path.Combine(root, "sub-" + request.Subtask.Id);
            await worktrees.CreateBranchWorktreeAsync(request.RepoPath, path, request.Branch, request.BaseCommit, ct);
            await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "scene a\n", ct);
            var commit = await worktrees.CommitAllAsync(path, "add a.txt", ct);
            await worktrees.RemoveWorktreeAsync(request.RepoPath, path, ct);
            return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, true, null, commit?.Commit);
        }
    }

    private sealed class BranchCommitRepairEngine(WorktreeManager worktrees, string root, Action<string> onCommit) : IRepairEngine
    {
        public async Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
        {
            var path = Path.Combine(root, "repair-" + Guid.NewGuid().ToString("N")[..8]);
            await worktrees.CreateWorktreeOnBranchAsync(request.RepoPath, path, request.Branch, ct);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(path, "fixed.txt"), "repaired duration\n", ct);
                var committed = await worktrees.CommitAllAsync(path, "repair final render", ct);
                onCommit(committed!.Commit);
                return new RepairOutcome(true, committed.Commit, 1, 0, [], null, 0m, 0m, null);
            }
            finally
            {
                await worktrees.RemoveWorktreeAsync(request.RepoPath, path, CancellationToken.None);
            }
        }
    }

    private static CheckStage RenderStage => new("render", "render", "final", Collect: ["out/**/*.mp4"]);

    private async Task<Setup> SetupAsync(CheckStage stage, bool testsPass = true, string prompt = "prompt")
    {
        var paths = new DataPaths(_data.Path);
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);

        var options = Options.Create(new CapatazOptions());
        var runner = new FakeStageRunner(_data.Path);
        var commands = new FakeCommands();
        var repairs = new List<RepairRequest>();
        var rolledBack = new List<(string To, string? Discarded)>();
        var pipeline = new CheckPipeline(new NoKinds(), new OneStage(stage), runner,
            Build.ArtifactCollector(paths, store, options), store, Build.FactualAudit(store, paths, runner),
            Build.BrowserCheckStep(store, paths, runner, options), options);
        var render = new FinalRender(pipeline, new MediaProbe(commands, options), Build.ArtifactStore(paths, store, options), runner, store,
            new BranchRepairs(
                (request, _) =>
                {
                    repairs.Add(request);
                    return Task.FromResult(new RepairOutcome(true, "c2", 1, 0, [], null, 0, 0, null));
                },
                (_, commit, _) => Task.FromResult<VerificationResult?>(
                    new VerificationResult(testsPass && !commit.Tested, 1, false, false, TimeSpan.Zero, ["1 failed"])),
                (_, _, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                (_, _, to, discarded) =>
                {
                    rolledBack.Add((to, discarded));
                    return Task.FromResult(true);
                }), new RepairUndo(store, Build.ArtifactStore(paths, store), (_, _, _, result) => Task.FromResult(result)), options);
        var job = new JobCreated(_data.Path, prompt, null, null, [], "HEAD", "base", false, Kind: "motion");
        return new Setup(render, new JobDelivery("job", job, [], "prompt", "fake"), runner, commands, repairs, rolledBack, store);
    }

    private sealed record Setup(FinalRender Render, JobDelivery Delivery, FakeStageRunner Runner, FakeCommands Commands,
        List<RepairRequest> Repairs, List<(string To, string? Discarded)> RolledBack, IEventStore Store)
    {
        public Task<IReadOnlyList<TaskEvent>> EventsAsync() => Store.ReadJobAsync("job", 0, CancellationToken.None);
    }

    private sealed class NoKinds : IKindRegistry
    {
        public KindDefinition Resolve(string kind, RepoConfig? repo) => new(kind, null, null, [], [], [], null);
    }

    private sealed class OneStage(CheckStage stage) : IStageSource
    {
        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) =>
            Task.FromResult<IReadOnlyList<CheckStage>>([stage]);
    }

    /// <summary>Every stage passes and leaves a two second video in its folder.</summary>
    private sealed class FakeStageRunner(string root) : IStageRunner
    {
        public List<string> Commits { get; } = [];

        public string? FailsAt { get; set; }

        public async Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct)
        {
            Commits.Add(commit);
            var worktree = Path.Combine(root, "worktree-" + commit);
            Directory.CreateDirectory(Path.Combine(worktree, "out"));
            await File.WriteAllBytesAsync(Path.Combine(worktree, "out", "video.mp4"), [0, 0, 0, 24, .. "ftypisom"u8.ToArray(), 0, 0, 0, 0], ct);
            if (afterRun is not null)
                await afterRun(worktree, ct);
            return new StageRun(commit != FailsAt, 0, false, false, TimeSpan.Zero, "", []);
        }

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(path == "timeline.json"
                ? """{"fps":30,"width":1920,"height":1080,"scenes":[{"id":"a","start":0,"duration":2}]}"""
                : null);
    }

    /// <summary>Answers for ffprobe and ffmpeg.</summary>
    private sealed class FakeCommands : ICommandRunner
    {
        public Queue<double> Durations { get; set; } = new();

        public Action? OnRun { get; set; }

        /// <summary>What ffmpeg measures until it writes a file; null when the video has no sound.</summary>
        public double? Loudness { get; set; }

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            OnRun?.Invoke();
            var stdout = "";
            if (Loudness is { } lufs && fileName == "ffmpeg")
            {
                if (arguments.Any(a => a.StartsWith("volume=5.5dB", StringComparison.Ordinal)))
                {
                    File.WriteAllText(arguments[^1], "leveled");
                    Loudness = -16;
                }

                return Task.FromResult(new CommandResult(0, false, false, TimeSpan.Zero, "",
                    FormattableString.Invariant($"  Integrated loudness:\n    I:         {lufs} LUFS\n")));
            }

            if (fileName == "ffprobe")
            {
                var seconds = Durations.Count > 0 ? Durations.Dequeue() : 2;
                stdout = "{\"streams\":[{\"codec_type\":\"video\",\"width\":1920,\"height\":1080,\"avg_frame_rate\":\"30/1\"}],"
                    + $"\"format\":{{\"duration\":\"{seconds}\"}}}}";
            }

            return Task.FromResult(new CommandResult(0, false, false, TimeSpan.Zero, stdout, ""));
        }
    }
}
