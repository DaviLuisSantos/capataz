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
    public async Task A_blocking_finding_goes_to_one_repair_and_the_critic_is_not_asked_again()
    {
        var critic = new FakeCritic
        {
            Findings = [new CriticFinding("blocking", "hierarchy", "the title is lost", 1.4, "intro"),
                new CriticFinding("warning", "palette", "close enough")],
        };
        var setup = await SetupAsync(critic);

        var result = await setup.Step.RunAsync(setup.Delivery, "branch", setup.Accepted(geometry: true), CancellationToken.None);

        Assert.Equal("c2", result.Commit);
        Assert.Equal(1, critic.Reviews);
        var request = Assert.Single(setup.Repairs);
        Assert.Equal(RepairKind.VisualFeedback, request.Kind);
        Assert.Equal("npm test", request.VerifyCommand);
        Assert.Equal(["[hierarchy] intro @ 1.4s: the title is lost"], request.FailureOutputTail);
        var events = await setup.VisualEventsAsync();
        Assert.Equal([JobEventTypes.VisualStarted, JobEventTypes.VisualFinished], events.Select(e => e.Type));
        var finished = events[1].GetPayload<VisualFinished>();
        Assert.False(finished.Unverified);
        Assert.NotNull(finished.Sheet);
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
        Assert.Equal(new FrameSample(42, 1.4, "intro", "middle"), Assert.Single(critic.Request!.Frames));
        Assert.False(File.Exists(critic.Request.SheetPath));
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
            new Dictionary<string, string> { ["frame"] = "42", ["seconds"] = "1.4", ["scene"] = "intro", ["reason"] = "middle" },
            CancellationToken.None);

        var kinds = new RubricKinds();
        var runner = new FakeStageRunner();
        var repairs = new List<RepairRequest>();
        Func<RepairRequest, CancellationToken, Task<RepairOutcome>> repair = (request, _) =>
        {
            repairs.Add(request);
            return Task.FromResult(new RepairOutcome(true, "c2", 1, 0, [], null, 0, 0, null));
        };
        var pipeline = new CheckPipeline(kinds, new GeometryOnly(), runner, Build.ArtifactCollector(paths, store, options), store, options);
        var step = new VisualStep(critic, new CheckStep(pipeline, repair, options), kinds, Build.ContactSheet(options, new FakeFfmpeg()),
            artifacts, runner, store, repair, options, (_, _) => Task.FromResult<IReadOnlyList<Capataz.Core.Workspaces.WorkspaceAttachment>>([]));
        var job = new JobCreated(_data.Path, "prompt", "npm test", null, [], "HEAD", "base", false, Kind: kind);
        return new Setup(step, new JobDelivery("job", job, [], "prompt", "fake"), still!.Id, repairs, store);
    }

    private sealed record Setup(VisualStep Step, JobDelivery Delivery, string Still, List<RepairRequest> Repairs, IEventStore Store)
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

        public Action? OnReview { get; init; }

        public int Reviews { get; private set; }

        public VisualRequest? Request { get; private set; }

        public (string Provider, string? Model)? Choose() => Available ? ("fake", null) : null;

        public Task<VisualVerdict> ReviewAsync(VisualRequest request, CancellationToken ct)
        {
            Reviews++;
            Request = request;
            OnReview?.Invoke();
            ct.ThrowIfCancellationRequested();
            var approved = Findings.All(f => f.Severity != "blocking");
            var review = new CriticReview(approved, "seen", Findings, "fake", 1, null, null);
            return Task.FromResult(new VisualVerdict(review, "fake", null, null));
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
            Task.FromResult<IReadOnlyList<CheckStage>>([new("geometry", "check", "integration")]);
    }

    private sealed class FakeStageRunner : IStageRunner
    {
        public Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct) =>
            Task.FromResult(new StageRun(true, 0, false, false, TimeSpan.Zero, "", []));

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    /// <summary>Writes the sheet ffmpeg would: its path is the last argument.</summary>
    private sealed class FakeFfmpeg : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            await File.WriteAllBytesAsync(arguments[^1], Png, ct);
            return new CommandResult(0, false, false, TimeSpan.Zero, "", "");
        }
    }
}
