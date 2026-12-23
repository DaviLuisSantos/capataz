using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Media;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class CheckPipelineTests : IDisposable
{
    private readonly TempDir _data = new("capataz-check-pipeline");

    public void Dispose() => _data.Dispose();

    internal sealed class FakeSource(params CheckStage[] stages) : IStageSource
    {
        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) =>
            Task.FromResult<IReadOnlyList<CheckStage>>(stages);
    }

    /// <summary>Answers each run from the commit and the stage, recording the ids that ran.</summary>
    internal sealed class FakeRunner(Func<string, CheckStage, StageRun> answer) : IStageRunner
    {
        public List<string> Ran { get; } = [];

        /// <summary>When set, the folder handed to the stage's collection.</summary>
        public string? Worktree { get; init; }

        public async Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct)
        {
            Ran.Add(stage.Id);
            if (Worktree is not null && afterRun is not null)
                await afterRun(Worktree, ct);
            return answer(commit, stage);
        }

        /// <summary>What the job wrote, by path or, for one commit, by commit:path; null fails the reading of the changes.</summary>
        public Dictionary<string, string>? Written { get; init; }

        /// <summary>The paths of every commit.</summary>
        public IReadOnlyList<string> Files { get; init; } = [];

        public Task<IReadOnlyList<string>> ListFilesAsync(string repo, string commit, CancellationToken ct) => Task.FromResult(FilesOf?.Invoke(commit) ?? Files);

        /// <summary>When set, the paths of one commit.</summary>
        public Func<string, IReadOnlyList<string>>? FilesOf { get; init; }

        /// <summary>When set, the paths added or changed between two commits.</summary>
        public Func<string, string, IReadOnlyList<string>>? Changed { get; init; }

        public string Base { get; init; } = "";

        /// <summary>PDF and Office files of the base.</summary>
        public int Documents { get; init; }

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult(Written?.GetValueOrDefault($"{commit}:{path}") ?? Written?.GetValueOrDefault(path));

        public Task<IReadOnlyList<string>> ChangedFilesAsync(string repo, string from, string to, CancellationToken ct) =>
            Changed is not null ? Task.FromResult(Changed(from, to))
            : Written is null ? throw new InvalidOperationException("no base commit") : Task.FromResult<IReadOnlyList<string>>([.. Written.Keys.Where(k => !k.Contains(':'))]);

        public Task<CommitText> ReadTextsAsync(string repo, string commit, CancellationToken ct) => Task.FromResult(new CommitText(Base, 0, Documents));
    }

    internal static StageRun Exit(int code, string stdout = "", params string[] tail) =>
        new(code == 0, code, false, false, TimeSpan.FromSeconds(1), stdout, tail);

    internal static JobCreated Job(string repo, string? kind) =>
        new(repo, "prompt", null, null, [], "HEAD", "base", false, Kind: kind);

    private static PooledDbContextFactory<CapatazDbContext> Database(DataPaths paths) => new(
        new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options);

    internal static async Task<(CheckPipeline Pipeline, IEventStore Store)> NewPipelineAsync(
        string folder, IStageSource source, IStageRunner runner, CapatazOptions? options = null)
    {
        var configured = Options.Create(options ?? new CapatazOptions());
        var paths = new DataPaths(folder);
        var factory = Database(paths);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        var store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var pipeline = new CheckPipeline(new KindRegistry(), source, runner, Build.ArtifactCollector(paths, store), store,
            Build.FactualAudit(store, paths, runner, configured, Build.SqliteWorkspaceStore(factory)), configured);
        return (pipeline, store);
    }

    [Fact]
    public async Task Stages_run_in_order_and_stop_at_the_first_blocking_failure()
    {
        var runner = new FakeRunner((_, stage) => stage.Id == "lint" || stage.Id == "stills" ? Exit(1, "", "boom") : Exit(0));
        var (pipeline, store) = await NewPipelineAsync(_data.Path, new FakeSource(
            new CheckStage("lint", "lint", "integration", Blocking: false),
            new CheckStage("geometry", "geometry", "integration"),
            new CheckStage("stills", "stills", "integration"),
            new CheckStage("after", "after", "integration"),
            new CheckStage("render", "render", "final")), runner);

        var run = await pipeline.RunAsync("job", Job(_data.Path, "motion"), "integration", "c1", CancellationToken.None);

        Assert.False(run.Passed);
        Assert.Equal(["lint", "geometry", "stills"], runner.Ran);
        var finding = Assert.Single(run.Stages[^1].Findings);
        Assert.Equal(("blocking", "exit", "boom"), (finding.Severity, finding.Rule, finding.Message));
        var events = await store.ReadJobAsync("job", 0, CancellationToken.None);
        Assert.Equal(3, events.Count(e => e.Type == JobEventTypes.CheckStarted));
        Assert.Equal(3, events.Count(e => e.Type == JobEventTypes.CheckFinished));
    }

    [Fact]
    public async Task A_warning_does_not_fail_the_stage()
    {
        var runner = new FakeRunner((_, _) => Exit(0, """[{"severity":"warning","rule":"contrast","message":"low"}]"""));
        var (pipeline, _) = await NewPipelineAsync(_data.Path,
            new FakeSource(new CheckStage("geometry", "geometry", "integration", "findings-json")), runner);

        var run = await pipeline.RunAsync("job", Job(_data.Path, "motion"), "integration", "c1", CancellationToken.None);

        Assert.True(run.Passed);
        var stage = Assert.Single(run.Stages);
        Assert.True(stage.Passed);
        Assert.Equal("contrast", Assert.Single(stage.Findings).Rule);
    }

    [Theory]
    [InlineData(0, "warning: unknown font family: x", true, "typst_warning")]
    [InlineData(1, "error: unknown variable: foo", false, "typst_error")]
    [InlineData(1, "typst is not a command", false, "exit")]
    public async Task A_typst_stage_reports_what_typst_says_and_a_failure_it_does_not_explain(int exit, string said, bool passes, string rule)
    {
        var runner = new FakeRunner((_, _) => Exit(exit, said, said));
        var (pipeline, _) = await NewPipelineAsync(_data.Path, new FakeSource(
            new CheckStage("compile", "typst compile", "integration", CheckStage.TypstParse)), runner);

        var run = await pipeline.RunAsync("job", Job(_data.Path, "document"), "integration", "c1", CancellationToken.None);

        Assert.Equal(passes, run.Passed);
        Assert.Equal(rule, Assert.Single(Assert.Single(run.Stages).Findings).Rule);
    }

    [Fact]
    public async Task A_promoted_warning_blocks_the_stage_and_the_others_stay_warnings()
    {
        var runner = new FakeRunner((_, _) => Exit(0, """
            [{"severity":"warning","rule":"canvas_overflow","message":"title"},{"severity":"warning","rule":"contrast","message":"low"}]
            """));
        var (pipeline, store) = await NewPipelineAsync(_data.Path, new FakeSource(
            new CheckStage("geometry", "geometry", "integration", "findings-json", PromoteWarnings: ["Canvas_Overflow"])), runner);

        var run = await pipeline.RunAsync("job", Job(_data.Path, "motion"), "integration", "c1", CancellationToken.None);

        Assert.False(run.Passed);
        var events = await store.ReadJobAsync("job", 0, CancellationToken.None);
        var check = events.Single(e => e.Type == JobEventTypes.CheckFinished).GetPayload<CheckFinished>();
        Assert.False(check.Passed);
        Assert.Equal(["blocking", "warning"], check.Findings.Select(f => f.Severity));
    }

    [Fact]
    public async Task The_facts_stage_blocks_an_invented_contact_and_knows_the_request_the_attachments_and_the_base()
    {
        var runner = new FakeRunner((_, _) => Exit(0))
        {
            Base = "site: https://aurora.com",
            Written = new()
            {
                ["main.md"] = "oi@aurora.com\nvendas@aurora.com\nhttps://aurora.com\n#7 suporte@aurora.com\ninventado@aurora.com",
                ["DESIGN.md"] = "inventado@aurora.com",
                ["theme.css"] = "@import url(https://fonts.example.com/a);",
            },
        };
        var (pipeline, store) = await NewPipelineAsync(_data.Path, new FakeSource(CheckStage.Facts), runner);
        var paths = new DataPaths(_data.Path);
        var workspaces = Build.SqliteWorkspaceStore(Database(paths));
        var workspace = (await workspaces.CreateAsync(new WorkspaceUpsert("Aurora"))).Workspace.Id;
        await workspaces.AddContextItemAsync(workspace, new WorkspaceContextItemCreate("file", "contatos.txt", "1_contatos.txt"));
        var folder = Directory.CreateDirectory(WorkspaceAttachments.FilesRoot(paths, workspace));
        File.WriteAllText(Path.Combine(folder.FullName, "1_contatos.txt"), "vendas@aurora.com");
        var job = Job(_data.Path, "document") with { Prompt = "Use oi@aurora.com", Issues = "suporte@aurora.com", WorkspaceId = workspace };

        var run = await pipeline.RunAsync("job", job, "integration", "c1", CancellationToken.None);

        Assert.False(run.Passed);
        Assert.Empty(runner.Ran);
        var finding = Assert.Single(Assert.Single(run.Stages).Findings);
        Assert.Contains("main.md:5: ", finding.Message);
        Assert.Contains("inventado@aurora.com", finding.Message);
        Assert.Equal(["check.started", "check.finished"], (await store.ReadJobAsync("job", 0, CancellationToken.None)).Select(e => e.Type));
    }

    [Fact]
    public async Task What_an_earlier_worker_answered_does_not_make_a_marker_the_subject()
    {
        var runner = new FakeRunner((_, _) => Exit(0)) { Written = new() { ["main.md"] = "Valor: TBD\n\nLorem ipsum dolor" } };
        var (pipeline, store) = await NewPipelineAsync(_data.Path, new FakeSource(CheckStage.Facts), runner);
        var scope = new EventScope("before", "s1");
        await store.AppendAsync("before", JobEventTypes.JobCreated, Job(_data.Path, "document") with { Prompt = "Explique o lorem ipsum" }, scope, CancellationToken.None);
        await store.AppendAsync("before", EventTypes.WorkerFinished, new WorkerFinished(0, null, 1, false, false, "Ficou um TBD no valor"), scope, CancellationToken.None);

        var run = await pipeline.RunAsync("job", Job(_data.Path, "document") with { ContinuesFrom = "before" }, "integration", "c1", CancellationToken.None);

        Assert.Equal([("blocking", true), ("warning", false)],
            Assert.Single(run.Stages).Findings.Select(f => (f.Severity, f.Message.Contains("TBD"))));
    }

    [Theory]
    [InlineData("cartao.jpg", 0, false, false)]
    [InlineData("reuniao.m4a", 0, false, false)]
    [InlineData("fonte.ttf", 0, false, true)]
    [InlineData(null, 2, false, false)]
    [InlineData(null, 0, true, false)]
    // The research is on in the options, and the lead did none.
    [InlineData(null, 0, false, true)]
    public async Task A_contact_only_warns_when_a_source_was_not_read(string? attachment, int documents, bool researched, bool blocks)
    {
        var runner = new FakeRunner((_, _) => Exit(0)) { Documents = documents, Written = new() { ["main.md"] = "oi@aurora.com" } };
        var options = new CapatazOptions { Lead = new LeadOptions { WebResearch = true } };
        var (pipeline, store) = await NewPipelineAsync(_data.Path, new FakeSource(CheckStage.Facts), runner, options);
        var workspaces = Build.SqliteWorkspaceStore(Database(new DataPaths(_data.Path)));
        var workspace = (await workspaces.CreateAsync(new WorkspaceUpsert("Aurora"))).Workspace.Id;
        if (attachment is not null)
            await workspaces.AddContextItemAsync(workspace, new WorkspaceContextItemCreate("file", attachment, $"1_{attachment}"));
        await store.AppendAsync("job", JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([]), [], [], WebResearch: researched ? true : null),
            new EventScope("job", null), CancellationToken.None);
        var job = Job(_data.Path, "document") with { Prompt = "Pesquise na web e escreva", WorkspaceId = workspace };

        var run = await pipeline.RunAsync("job", job, "integration", "c1", CancellationToken.None);

        Assert.Equal(!blocks, run.Passed);
        Assert.Contains("oi@aurora.com", Assert.Single(Assert.Single(run.Stages).Findings).Message);
    }

    [Theory]
    [InlineData(true, "nothing_audited")]
    [InlineData(false, "audit_unavailable")]
    public async Task A_facts_stage_with_nothing_to_audit_or_that_breaks_says_so_and_does_not_block(bool readable, string rule)
    {
        var runner = new FakeRunner((_, _) => Exit(0)) { Written = readable ? [] : null };
        var (pipeline, _) = await NewPipelineAsync(_data.Path, new FakeSource(CheckStage.Facts), runner);

        var run = await pipeline.RunAsync("job", Job(_data.Path, "document"), "integration", "c1", CancellationToken.None);

        Assert.True(run.Passed);
        var stage = Assert.Single(run.Stages);
        Assert.Equal((readable, rule), (stage.Passed, Assert.Single(stage.Findings).Rule));
    }

    [Fact]
    public async Task The_stills_stage_stores_seconds_and_scene_in_the_meta()
    {
        var worktree = Path.Combine(_data.Path, "worktree");
        Directory.CreateDirectory(Path.Combine(worktree, "frames"));
        File.WriteAllText(Path.Combine(worktree, "frames", "element-042.jpeg"), "still");
        var frames = new StageFrames([new FrameSample(42, 1.4, "intro", "middle")], 1920, 1080);
        var runner = new FakeRunner((_, _) => Exit(0)) { Worktree = worktree };
        var (pipeline, store) = await NewPipelineAsync(_data.Path,
            new FakeSource(new CheckStage("stills", "stills", "integration", Collect: ["frames/**"], Frames: frames)), runner);

        await pipeline.RunAsync("job", Job(_data.Path, "motion"), "integration", "c1", CancellationToken.None);

        var events = await store.ReadJobAsync("job", 0, CancellationToken.None);
        var meta = events.Single(e => e.Type == JobEventTypes.ArtifactStored).GetPayload<ArtifactStored>().Meta!;
        Assert.Equal(("42", "1.4", "intro", "middle"), (meta["frame"], meta["seconds"], meta["scene"], meta["reason"]));
        Assert.Equal(("1920", "1080"), (meta["width"], meta["height"]));
    }

    [Fact]
    public async Task A_code_job_runs_no_stage_and_writes_no_check_event()
    {
        var runner = new FakeRunner((_, _) => Exit(1));
        var (pipeline, store) = await NewPipelineAsync(_data.Path,
            new FakeSource(new CheckStage("lint", "lint", "integration")), runner);

        var run = await pipeline.RunAsync("job", Job(_data.Path, null), "integration", "c1", CancellationToken.None);

        Assert.True(run.Passed);
        Assert.Empty(run.Stages);
        Assert.Empty(runner.Ran);
        Assert.Empty(await store.ReadJobAsync("job", 0, CancellationToken.None));
    }
}
