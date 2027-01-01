using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class VisualStepTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    private readonly TempDir _data = new("capataz-visual-step");

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task A_code_job_writes_no_visual_event()
    {
        var setup = await SetupAsync(new FakeCritic(), kind: null);

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c1", result.Commit);
        Assert.Empty(await setup.VisualEventsAsync());
    }

    [Fact]
    public async Task A_blocking_finding_goes_to_a_repair_and_the_critic_looks_at_what_it_left()
    {
        var critic = new FakeCritic
        {
            BlockingLooks = 1,
            Findings = [new CriticFinding("blocking", "hierarchy", "the title is lost", 1.4, "intro"),
                new CriticFinding("warning", "palette", "close enough")],
        };
        var setup = await SetupAsync(critic);

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c2", result.Commit);
        Assert.Equal(2, critic.Reviews);
        var request = Assert.Single(setup.Repairs);
        Assert.Equal(RepairKind.VisualFeedback, request.Kind);
        Assert.Equal("npm test", request.VerifyCommand);
        // The warning alone would start no repair: here it goes along.
        Assert.Equal("[hierarchy] intro @ 1.4s: the title is lost", request.FailureOutputTail[0]);
        Assert.Equal("[palette] close enough", request.FailureOutputTail[^1]);
        Assert.Null(critic.Request!.Unseen);
        var events = await setup.VisualEventsAsync();
        Assert.Equal([JobEventTypes.VisualStarted, JobEventTypes.VisualFinished, JobEventTypes.VisualStarted, JobEventTypes.VisualFinished],
            events.Select(e => e.Type));
        Assert.Equal("c2", events[2].GetPayload<VisualStarted>().Commit);
        Assert.False(events[1].GetPayload<VisualFinished>().Review!.Approved);
        var finished = events[3].GetPayload<VisualFinished>();
        Assert.True(finished.Review!.Approved);
        Assert.False(finished.Unverified);
        Assert.NotNull(finished.Sheet);
    }

    [Fact]
    public async Task A_critic_that_still_blocks_after_two_repairs_leaves_the_delivery_unverified()
    {
        var critic = new FakeCritic { Findings = [new CriticFinding("blocking", "legibility", "glued words")] };
        var setup = await SetupAsync(critic);

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c3", result.Commit);
        Assert.Equal(2, setup.Repairs.Count);
        Assert.Equal(3, critic.Reviews);
        Assert.True((await setup.VisualEventsAsync())[^1].GetPayload<VisualFinished>().Unverified);
    }

    [Fact]
    public async Task A_second_repair_that_left_less_to_block_gets_a_third()
    {
        static CriticFinding In(string scene) => new("blocking", "framing", "empty", 1, scene);
        var critic = new FakeCritic { Findings = [In("a"), In("b")], BlockingLooks = 3, LaterLooks = look => look == 2 ? [In("a"), In("b")] : [In("a")] };
        var setup = await SetupAsync(critic);

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c4", result.Commit);
        Assert.Equal(3, setup.Repairs.Count);
    }

    [Fact]
    public async Task A_repair_that_leaves_more_to_block_is_undone_and_tried_once_more()
    {
        var finding = new CriticFinding("blocking", "legibility", "glued words");
        var setup = await SetupAsync(new FakeCritic { Findings = [finding], LaterFindings = [finding, finding, finding] });

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c1", result.Commit);
        Assert.Equal([("c1", "c2"), ("c1", "c3")], setup.RolledBack);
        Assert.Equal(2, setup.Repairs.Count);
        Assert.DoesNotContain(VisualStep.UndoneNote, setup.Repairs[0].FailureOutputTail);
        Assert.Contains(VisualStep.UndoneNote, setup.Repairs[1].FailureOutputTail);
        var finished = (await setup.VisualEventsAsync()).Where(e => e.Type == JobEventTypes.VisualFinished)
            .Select(e => e.GetPayload<VisualFinished>()).ToList();
        Assert.Equal([1, 3, 1, 3, 1], finished.Select(f => f.Review!.Findings.Count));
        Assert.Equal((true, finished[0].Sheet), (finished[^1].Unverified, finished[^1].Sheet));
    }

    [Fact]
    public async Task More_remarks_on_the_same_scene_do_not_undo_a_repair()
    {
        var finding = new CriticFinding("blocking", "legibility", "glued words", 1.4, "intro");
        var setup = await SetupAsync(new FakeCritic { Findings = [finding], LaterFindings = [finding, finding, finding] });

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c3", result.Commit);
        Assert.Empty(setup.RolledBack);
    }

    [Fact]
    public async Task With_no_provider_that_takes_images_the_job_ends_unverified()
    {
        var setup = await SetupAsync(new FakeCritic { Available = false });

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c1", result.Commit);
        var finished = Assert.Single(await setup.VisualEventsAsync()).GetPayload<VisualFinished>();
        Assert.True(finished.Unverified);
        Assert.Equal("no available provider takes images", finished.Skipped);
    }

    [Fact]
    public async Task Without_a_geometry_stage_an_approval_still_ends_unverified()
    {
        var critic = new FakeCritic();
        var setup = await SetupAsync(critic);

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: false), CancellationToken.None);

        Assert.Equal("c1", result.Commit);
        Assert.Empty(setup.Repairs);
        Assert.Equal(new FrameSample(42, 1.4, "intro", "cut", 0.2), Assert.Single(critic.Request!.Frames));
        Assert.Contains("text='1.4s, entrance, 0.2 s after the cut (intro)'", setup.Ffmpeg.Graph);
        Assert.False(File.Exists(critic.Request.SheetPath));
        Assert.Contains("is the edge of the frame", VisualCritic.BuildPrompt(critic.Request));
        Assert.DoesNotContain("is the edge of the frame", VisualCritic.BuildPrompt(critic.Request with { Outlined = false }));
        var finished = (await setup.VisualEventsAsync())[^1].GetPayload<VisualFinished>();
        Assert.True(finished.Unverified);
        Assert.True(finished.Review!.Approved);
    }

    [Fact]
    public async Task A_cancelled_review_ends_with_its_finished_event_and_nothing_after()
    {
        using var cts = new CancellationTokenSource();
        var setup = await SetupAsync(new FakeCritic { OnReview = cts.Cancel });

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), cts.Token);

        Assert.True(result.Cancelled);
        Assert.Null(result.Commit);
        Assert.Empty(setup.Repairs);
        var last = (await setup.Store.ReadJobAsync("job", 0, CancellationToken.None))[^1];
        Assert.Equal(JobEventTypes.VisualFinished, last.Type);
        Assert.Equal("cancelled", last.GetPayload<VisualFinished>().Skipped);
    }

    private async Task<Setup> SetupAsync(FakeCritic critic, string? kind = "motion")
    {
        var paths = new DataPaths(_data.Path);
        var db = new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);

        var options = Options.Create(new CapatazOptions());
        var artifacts = Build.ArtifactStore(paths, store, options);
        var file = Path.Combine(_data.Path, "frame-42.png");
        await File.WriteAllBytesAsync(file, Png);
        var still = await artifacts.StoreAsync("job", file, "out/frame-42.png", ArtifactRoles.Preview, null, "stills",
            new Dictionary<string, string> { ["frame"] = "42", ["seconds"] = "1.4", ["scene"] = "intro", ["reason"] = "cut", ["fromCut"] = "0.2", ["width"] = "1920", ["height"] = "1080" },
            CancellationToken.None);

        var kinds = new RubricKinds();
        var runner = new FakeStageRunner();
        var repairs = new List<RepairRequest>();
        var rolledBack = new List<(string Commit, string? Discarded)>();
        var ffmpeg = new FakeFfmpeg();
        Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair = (request, _) =>
        {
            repairs.Add(request);
            return Task.FromResult(new RepairOutcome(true, $"c{repairs.Count + 1}", 1, 0, [], null, 0, 0, null));
        };
        var pipeline = new CheckPipeline(kinds, new GeometryOnly(), runner, Build.ArtifactCollector(paths, store, options), store, Build.FactualAudit(store, paths, runner),
            Build.BrowserCheckStep(store, paths, runner, options), options);
        var step = new VisualStep(critic, new CheckStep(pipeline, new BranchRepairs(repair,
                (_, _, _) => Task.FromResult<Capataz.Core.Verification.VerificationResult?>(null), (_, _, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
                (_, _, commit, discarded) =>
                {
                    rolledBack.Add((commit, discarded));
                    return Task.FromResult(true);
                }),
            new RepairUndo(store, Build.ArtifactStore(paths, store), (_, _, _, result) => Task.FromResult(result)), options), kinds, Build.ContactSheet(options, ffmpeg),
            artifacts, runner, store, options, (_, _) => Task.FromResult<IReadOnlyList<Capataz.Core.Workspaces.WorkspaceAttachment>>([]));
        var job = new JobCreated(_data.Path, "prompt", "npm test", null, [], "HEAD", "base", false, Kind: kind);
        return new Setup(step, new JobDelivery("job", job, [], "prompt", "fake"), still!.Id, repairs, rolledBack, store, ffmpeg);
    }

    private sealed record Setup(VisualStep Step, JobDelivery Delivery, string Still, List<RepairRequest> Repairs,
        List<(string Commit, string? Discarded)> RolledBack, IEventStore Store, FakeFfmpeg Ffmpeg)
    {
        public CheckStepResult Accepted(bool geometry)
        {
            var stills = new CheckFinished("stills", true, 0, false, 0, [], [], [Still]);
            IReadOnlyList<CheckFinished> stages = geometry ? [new("geometry", true, 0, false, 0, [], []), stills] : [stills];
            return new CheckStepResult("c1", false, null, [], stages);
        }

        public async Task<IReadOnlyList<TaskEvent>> VisualEventsAsync() =>
            (await Store.ReadJobAsync("job", 0, CancellationToken.None))
                .Where(e => e.Type is JobEventTypes.VisualStarted or JobEventTypes.VisualFinished)
                .ToList();
    }

    private sealed class FakeCritic : IVisualCritic
    {
        public bool Available { get; init; } = true;

        public IReadOnlyList<CriticFinding> Findings { get; init; } = [];

        /// <summary>What the looks after the first one report; null when it is the same.</summary>
        public IReadOnlyList<CriticFinding>? LaterFindings { get; init; }

        /// <summary>What each look after the first one reports, by its number; null when they are all the same.</summary>
        public Func<int, IReadOnlyList<CriticFinding>>? LaterLooks { get; init; }

        /// <summary>Looks that report <see cref="Findings"/>; the ones after them approve.</summary>
        public int BlockingLooks { get; init; } = int.MaxValue;

        public Action? OnReview { get; init; }

        public int Reviews { get; private set; }

        public VisualRequest? Request { get; private set; }

        public (string Provider, string? Model)? Choose() => Available ? ("fake", null) : null;

        public Task<CriticVerdict> ReviewAsync(VisualRequest request, CancellationToken ct)
        {
            Reviews++;
            Request = request;
            OnReview?.Invoke();
            ct.ThrowIfCancellationRequested();
            var findings = Reviews > BlockingLooks ? [] : Reviews > 1 ? LaterLooks?.Invoke(Reviews) ?? LaterFindings ?? Findings : Findings;
            var approved = findings.All(f => f.Severity != "blocking");
            var review = new CriticReview(approved, "seen", findings, "fake", 1, null, null);
            return Task.FromResult(new CriticVerdict(review, "fake", null, null));
        }
    }

    private sealed class RubricKinds : IKindRegistry
    {
        public KindDefinition Resolve(string kind, RepoConfig? repo) => new(kind, null, null, [], [], [], "rubric");
    }

    private sealed class GeometryOnly : IStageSource
    {
        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) =>
            Task.FromResult<IReadOnlyList<CheckStage>>([new("geometry", "check", "integration"), new("stills", "snapshot", "integration", Collect: ["out/*.png"])]);
    }

    private sealed class FakeStageRunner : IStageRunner
    {
        public async Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct)
        {
            using var worktree = new TempDir("capataz-visual-stage");
            Directory.CreateDirectory(Path.Combine(worktree.Path, "out"));
            await File.WriteAllBytesAsync(Path.Combine(worktree.Path, "out", $"{commit}.png"), Png, ct);
            if (afterRun is not null)
                await afterRun(worktree.Path, ct);
            return new StageRun(true, 0, false, false, TimeSpan.Zero, "", []);
        }

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    /// <summary>Writes the sheet ffmpeg would: its path is the last argument.</summary>
    private sealed class FakeFfmpeg : ICommandRunner
    {
        public string Graph { get; private set; } = "";

        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            Graph = arguments[arguments.ToList().IndexOf("-filter_complex") + 1];
            await File.WriteAllBytesAsync(arguments[^1], Png, ct);
            return new CommandResult(0, false, false, TimeSpan.Zero, "", "");
        }
    }
}
