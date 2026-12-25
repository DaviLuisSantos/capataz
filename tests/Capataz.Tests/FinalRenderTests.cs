using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            OnRun?.Invoke();
            var stdout = "";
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
