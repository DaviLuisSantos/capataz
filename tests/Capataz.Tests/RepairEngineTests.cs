using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class RepairEngineTests : IAsyncLifetime
{
    // Cheap, cross-platform "build": passes only when build.txt contains FIXED.
    private static readonly string VerifyCommand = OperatingSystem.IsWindows()
        ? "findstr /c:FIXED build.txt"
        : "grep -q FIXED build.txt";

    private const string Branch = "capataz/job-test/s1";

    private readonly TempDir _data = new("capataz-repair");
    private TempGitRepo _repo = null!;
    private WorktreeManager _worktrees = null!;
    private SqliteEventStore _store = null!;
    private DataPaths _paths = null!;
    private readonly TaskEventHub _hub = new();

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _worktrees = new WorktreeManager(_repo.Git, Build.Reaper());
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, _hub, TimeProvider.System);

        // The subtask "built" something that fails verification.
        var path = Path.Combine(_data.Path, "seed");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, path, Branch, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(path, "build.txt"), "broken\n");
        await _worktrees.CommitAllAsync(path, "subtask work");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, path);
    }

    public Task DisposeAsync()
    {
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private static FakeWorkerOptions Fixer(string name) => new() { Name = name, FileName = "build.txt", Content = "FIXED\n" };

    private static FakeWorkerOptions Bad(string name) => new() { Name = name, FileName = "build.txt", Content = "still broken\n" };

    private RepairEngine Engine(FakeWorkerOptions rung1, FakeWorkerOptions claude, Action<RepairOptions>? configure = null) =>
        Engine(new FakeWorker(rung1), new FakeWorker(claude), configure);

    private RepairEngine Engine(IWorker rung1, IWorker claude, Action<RepairOptions>? configure = null, TrajectoryOptions? trajectory = null,
        int pollSeconds = 120)
    {
        var capataz = new CapatazOptions();
        capataz.Admission.PollSeconds = pollSeconds;
        if (trajectory is not null)
            capataz.Trajectory = trajectory;
        // The default is on; the tests that do not ask for the reset keep the failed attempt in place.
        capataz.Repair.CleanCrossFamilyReset = false;
        configure?.Invoke(capataz.Repair);
        return Build.RepairEngine(
            new WorkerRegistry([rung1]),
            claude,
            _worktrees,
            new Verifier(_worktrees),
            _store,
            _paths,
            Options.Create(capataz),
            hub: _hub);
    }

    private RepairRequest Request(string jobId, string workerName) => new(
        jobId, "s1", RepairKind.SubtaskBuild, _repo.Path, Branch, "Make the build pass", workerName, VerifyCommand,
        ["build.txt"], ["error: build.txt is broken"], [], null);

    private async Task<List<string>> EventTypesAsync(string jobId) =>
        (await _store.ReadJobAsync(jobId)).Select(e => e.Type).Where(t => t != JobEventTypes.DataSent).ToList();

    private async Task AssertNoWorktreesLeftAsync()
    {
        Assert.Empty(Directory.GetDirectories(_paths.WorktreesDirectory).Where(d => Path.GetFileName(d).StartsWith("repair-", StringComparison.Ordinal)));
        Assert.Empty(Build.WorktreesIn(_paths.VerifyDirectory));
        Assert.True(await _worktrees.BranchExistsAsync(_repo.Path, Branch));
    }

    [Fact]
    public async Task Fixed_on_rung_1()
    {
        var engine = Engine(Fixer("fixer"), Bad("claude"));

        var outcome = await engine.RepairAsync(Request("job1", "fixer"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RungUsed);
        Assert.Equal(0, outcome.ClaudeCalls);
        Assert.Null(outcome.Reason);
        Assert.NotNull(outcome.Tokens);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.Equal(["repair.started", "repair.finished"], await EventTypesAsync("job1"));
        var events = await _store.ReadJobAsync("job1");
        Assert.All(events, e => Assert.Equal("s1", e.SubtaskId));
        var started = events[0].GetPayload<RepairStarted>();
        Assert.Equal(new RepairStarted("subtask:s1", 1, 1, "fixer", "build_failed"), started with { Route = null });
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task A_build_repair_keeps_the_attempt_that_fails_less_and_undoes_the_one_that_fails_more()
    {
        static string Errors(int count) => string.Concat(Enumerable.Range(1, count).Select(i => $"A.cs(1,1): error CS000{i}: x{i}\n"));
        var found = new List<string>();
        var prompts = new List<string>();
        var builds = new Queue<string>([Errors(1), Errors(3), Errors(1)]);
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            var file = Path.Combine(worktree, "build.txt");
            found.Add((await File.ReadAllTextAsync(file, ct)).ReplaceLineEndings("\n"));
            await File.WriteAllTextAsync(file, builds.Dequeue(), ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        }, prompts.Add);
        var engine = Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 3; o.Rung2Attempts = 0; });

        var outcome = await engine.RepairAsync(Request("job1", "fixer") with
        {
            FailureOutputTail = Errors(2).Split('\n'),
            VerifyCommand = OperatingSystem.IsWindows() ? "type build.txt & exit /b 1" : "cat build.txt; exit 1",
        }, null, CancellationToken.None);

        // The third attempt starts from the first one's work, not from the second's.
        Assert.Equal(["broken\n", Errors(1), Errors(1)], found);
        Assert.Contains("failures went from 2 to 1", prompts[1]);
        Assert.Contains("undone because it made things worse", prompts[2]);
        Assert.DoesNotContain("## Dead ends", prompts[0]);
        Assert.Contains("changed build.txt -> 3 build error(s), first: A.cs: error CS0001: x1", prompts[2]);
        // The third wrote what was already there: it tried nothing.
        Assert.Equal(2, outcome.DeadEnds!.Count);
    }

    [Fact]
    public void The_dead_ends_keep_the_latest_when_they_do_not_all_fit()
    {
        var text = DeadEndLedger.Render([.. Enumerable.Range(1, 20).Select(i =>
            new DeadEndEntry("w", "f", $"approach {i} {new string('x', 300)}", "", "it broke"))])!;

        Assert.True(text.Length <= 3_000);
        Assert.Contains("approach 20 ", text);
        Assert.DoesNotContain("approach 1 ", text);
    }

    [Fact]
    public async Task The_next_attempt_at_check_findings_reads_the_findings_of_the_last_check_not_its_json()
    {
        var report = "{\n\"findings\": [{\"severity\": \"warning\", \"code\": \"overflow\", \"message\": \"glow\"},\n"
            + "{\"severity\": \"error\", \"code\": \"off_frame\", \"selector\": \"#title\", \"message\": \"leaves the canvas\"}],\n"
            + string.Concat(Enumerable.Repeat("\"filler\": 0,\n", 200)) + "\"ok\": false }\n";
        var file = Path.Combine(_data.Path, "report.json");
        await File.WriteAllTextAsync(file, report);
        var prompts = new List<string>();
        var count = 0;
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            await File.WriteAllTextAsync(Path.Combine(worktree, "build.txt"), $"attempt {++count}\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        }, prompts.Add);
        var engine = Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 2; o.Rung2Attempts = 0; });
        var print = OperatingSystem.IsWindows() ? $"type \"{file}\" & exit /b 1" : $"cat '{file}'; exit 1";

        var outcome = await engine.RepairAsync(
            Request("job1", "fixer") with { Kind = RepairKind.CheckFindings, VerifyCommand = print }, null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Contains("[off_frame] #title: leaves the canvas", prompts[1]);
        Assert.DoesNotContain("filler", prompts[1]);
        Assert.Equal(["[off_frame] #title: leaves the canvas", "[overflow]: glow"], outcome.LastOutput);
    }

    [Fact]
    public async Task The_verification_of_a_repair_has_the_script_and_the_frames_of_the_geometry_stage()
    {
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            await File.WriteAllTextAsync(Path.Combine(worktree, "build.txt"), "fixed\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        });
        const string check = "node -e \"const f=require('fs');process.exit(f.existsSync('.capataz/remotion-geometry.mjs')"
            + "&&f.readFileSync('.capataz/frames.json','utf8').includes('45')?0:1)\"";

        var outcome = await Engine(worker, new FakeWorker(Bad("claude"))).RepairAsync(
            Request("job1", "fixer") with
            {
                Kind = RepairKind.CheckFindings, VerifyCommand = check, Frames = new([new(45, 1.5, "intro", "middle")], 1920, 1080),
            }, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public async Task A_repair_waits_for_the_quota_of_its_only_worker()
    {
        var runs = 0;
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            if (++runs == 1)
                return new WorkerResult(1, null, null, false, false, TimeSpan.Zero, FailureReason: "quota exceeded · retry-after-ms: 50");
            await File.WriteAllTextAsync(Path.Combine(worktree, "build.txt"), "FIXED\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        });

        var outcome = await Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 1; o.Rung2Attempts = 0; }, pollSeconds: 0)
            .RepairAsync(Request("job1", "fixer"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task A_repair_that_holds_an_accepted_commit_does_not_wait_hours_for_the_quota()
    {
        var worker = new StubWorker("fixer", (_, _) => Task.FromResult(
            new WorkerResult(1, null, null, false, false, TimeSpan.Zero, FailureReason: "quota exceeded · retry-after: 7200")));

        var outcome = await Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 1; o.Rung2Attempts = 0; }, pollSeconds: 0)
            .RepairAsync(Request("job1", "fixer") with { HoldsAccepted = true }, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(outcome.Succeeded);
        Assert.Contains("quota exceeded", outcome.LastReason);
    }

    [Fact]
    public async Task An_attempt_that_leaves_the_check_worse_is_taken_off_the_branch_and_the_next_one_is_told_why()
    {
        static string Finding(string severity, string rule) => $"{{\"severity\":\"{severity}\",\"rule\":\"{rule}\",\"message\":\"m\"}}";
        var found = new List<string>();
        var prompts = new List<string>();
        // Worse, then better, then worse again: none passes.
        var reports = new Queue<string>([
            $"[{Finding("blocking", "overlap")},{Finding("blocking", "motion_frozen")}]",
            $"[{Finding("warning", "contrast")}]",
            $"[{Finding("blocking", "off_frame")}]"]);
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            var file = Path.Combine(worktree, "build.txt");
            found.Add((await File.ReadAllTextAsync(file, ct)).Trim());
            await File.WriteAllTextAsync(file, reports.Dequeue() + "\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        }, prompts.Add);
        var engine = Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 3; o.Rung2Attempts = 0; });
        var start = new CheckFinished("geometry", false, 1, false, 0, [new CheckFinding("blocking", "overlap", "m")], []);

        var outcome = await engine.RepairAsync(
            Request("job1", "fixer") with
            {
                SubtaskId = null, Kind = RepairKind.CheckFindings, FailedCheck = start, FailureOutputTail = ["[overlap]: m"],
                VerifyCommand = OperatingSystem.IsWindows() ? "type build.txt & exit /b 1" : "cat build.txt; exit 1",
            }, null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("broken", found[1]);
        Assert.Contains("regressed: introduced 1 new blocking finding(s) (motion_frozen) in the geometry stage", prompts[1]);
        Assert.Contains("contrast", found[2]);
        Assert.Equal("[contrast]: m", outcome.LastOutput[0]);
        Assert.Contains("(off_frame)", outcome.LastOutput[1]);
        Assert.Equal(outcome.BestCommit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.Contains("contrast", await _worktrees.DiffAsync(_repo.Path, _repo.InitialCommit, Branch));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_warning_the_stage_promotes_counts_as_blocking_in_an_attempt_whatever_the_exit_code(int exit)
    {
        var found = new List<string>();
        var prompts = new List<string>();
        var reports = new Queue<string>([
            """[{"severity":"warning","rule":"canvas_overflow","message":"m"},{"severity":"warning","rule":"motion_frozen","message":"m"}]""",
            "[]"]);
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            var file = Path.Combine(worktree, "build.txt");
            found.Add((await File.ReadAllTextAsync(file, ct)).Trim());
            await File.WriteAllTextAsync(file, reports.Dequeue() + "\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        }, prompts.Add);
        var engine = Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 2; o.Rung2Attempts = 0; });

        var outcome = await engine.RepairAsync(
            Request("job1", "fixer") with
            {
                SubtaskId = null, Kind = RepairKind.CheckFindings, FailureOutputTail = ["[canvas_overflow]: m"],
                FailedCheck = new CheckFinished("geometry", false, exit, false, 0, [new CheckFinding("blocking", "canvas_overflow", "m")], []),
                PromoteWarnings = ["Canvas_Overflow", "motion_frozen"],
                VerifyCommand = OperatingSystem.IsWindows() ? $"type build.txt & exit /b {exit}" : $"cat build.txt; exit {exit}",
            }, null, CancellationToken.None);

        Assert.Equal(["broken", "broken"], found);
        Assert.Contains("regressed: introduced 1 new blocking finding(s) (motion_frozen) in the geometry stage", prompts[1]);
        Assert.Equal(exit == 0, outcome.Succeeded);
    }

    [Theory]
    [InlineData("""[{"severity":"warning","rule":"contrast","message":"m"}]""", true)]
    [InlineData("""[{"severity":"blocking","rule":"off_frame","message":"m"}]""", false)]
    public async Task Another_family_builds_on_an_attempt_only_when_the_check_got_strictly_better(string report, bool kept)
    {
        var found = new List<string>();
        StubWorker Writes(string name, string content) => new(name, async (worktree, ct) =>
        {
            var file = Path.Combine(worktree, "build.txt");
            found.Add((await File.ReadAllTextAsync(file, ct)).Trim());
            await File.WriteAllTextAsync(file, content + "\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        });
        var engine = Engine(Writes("codex", report), Writes("claude", "nothing readable"),
            o => { o.CleanCrossFamilyReset = true; o.Rung1Attempts = 1; o.Rung2Attempts = 1; });

        await engine.RepairAsync(
            Request("job1", "codex") with
            {
                SubtaskId = null, Kind = RepairKind.CheckFindings, FailureOutputTail = ["[overlap]: m"],
                FailedCheck = new CheckFinished("geometry", false, 1, false, 0, [new CheckFinding("blocking", "overlap", "m")], []),
                VerifyCommand = OperatingSystem.IsWindows() ? "type build.txt & exit /b 1" : "cat build.txt; exit 1",
            }, null, CancellationToken.None);

        Assert.Equal(["broken", kept ? report : "broken"], found);
    }

    [Fact]
    public async Task The_next_attempt_reads_the_typst_errors_of_the_last_one_as_findings()
    {
        // A real report of typst 0.15.1, but for the path of the worktree.
        const string report = """
            error: unclosed delimiter
              ┌─ \\?\C:\verify\0\build.txt:42:30
              │
            42│ | R$ 10 |
              │    ^

              while including `build.txt` at \\?\C:\verify\0\main.typ:25:1
                include "build.txt"
            """;
        var prompts = new List<string>();
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            await File.WriteAllTextAsync(Path.Combine(worktree, "build.txt"), $"{report}\n{prompts.Count}\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        }, prompts.Add);
        var engine = Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 2; o.Rung2Attempts = 0; });

        var outcome = await engine.RepairAsync(
            Request("job1", "fixer") with
            {
                SubtaskId = null, Kind = RepairKind.CheckFindings, FailureOutputTail = ["[typst_error]: a.typ:1:1: expected content"],
                CheckParse = Capataz.Core.Kinds.CheckStage.TypstParse,
                VerifyCommand = OperatingSystem.IsWindows() ? "type build.txt & exit /b 1" : "cat build.txt; exit 1",
            }, null, CancellationToken.None);

        Assert.Contains("[typst_error]: build.txt:42:30: unclosed delimiter (while including `build.txt` at main.typ:25:1)", prompts[1]);
        Assert.DoesNotContain("┌─", prompts[1]);
        Assert.Null(outcome.BestCommit);
    }

    [Fact]
    public async Task A_repair_of_a_video_gets_the_rules_its_workers_had()
    {
        await _store.AppendAsync("job1", JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Make a video", null, null, [], "HEAD", _repo.InitialCommit, false, Kind: "motion"),
            new EventScope("job1", null));
        var prompts = new List<string>();
        var worker = new StubWorker("fixer", (_, _) =>
            Task.FromResult(new WorkerResult(0, null, null, false, false, TimeSpan.Zero)), prompts.Add);

        await Engine(worker, new FakeWorker(Bad("claude"))).RepairAsync(Request("job1", "fixer"), null, CancellationToken.None);

        Assert.Contains("## Rules for this kind of job", prompts[0]);
        Assert.Contains("is not itself a clip", prompts[0]);
        Assert.Contains("stays declared as missing", prompts[0]);
    }

    [Fact]
    public async Task A_repair_of_a_delivery_removes_what_it_emptied_and_says_what_is_left()
    {
        const string Branch = "capataz/job-test/integration";
        async Task WriteAsync(string folder, params (string Name, string Text)[] files)
        {
            foreach (var (name, text) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, name))!);
                await File.WriteAllTextAsync(Path.Combine(folder, name), text);
            }
        }
        var path = Path.Combine(_data.Path, "seed-general");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, path, Branch, _repo.InitialCommit);
        await WriteAsync(path, ("plano.md", "# Plano\n"), ("vazio.md", ""), ("pendencias.txt", ""), ("lista.txt", "a\n"));
        await _worktrees.CommitAllAsync(path, "work");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, path);
        await _store.AppendAsync("job1", JobEventTypes.JobCreated,
            new JobCreated(_repo.Path, "Escreva o plano", null, null, [], "HEAD", _repo.InitialCommit, false, Kind: "general"));
        await _store.AppendAsync("job1", EventTypes.TaskCompleted, new TaskCompleted(true, Partial: "a data"));
        string? prompt = null;
        var worker = new StubWorker("fixer", async (folder, _) =>
        {
            // The README is the repository's own: it stays, even empty.
            await WriteAsync(folder, ("out/plano.md", "# Plano\n"), ("plano.md", "\n"), ("README.md", ""), ("lista.txt", ""));
            return new WorkerResult(0, null, "Moved.\n\nSTATUS: complete", false, false, TimeSpan.Zero);
        }, p => prompt = p);

        var outcome = await Engine(worker, new FakeWorker(Bad("claude"))).RepairAsync(
            Request("job1", "fixer") with { SubtaskId = null, Kind = RepairKind.CheckFindings, Branch = Branch, VerifyCommand = "", Misplaced = ["plano.md", "pendencias.txt", "README.md"] }, null, CancellationToken.None);

        // Only what this repair was asked to move and had content: an empty file may be one the user made.
        Assert.Equal(["README.md", "lista.txt", "out/plano.md", "pendencias.txt", "vazio.md"], (await _worktrees.ListFilesAsync(_repo.Path, outcome.Commit!)).Order(StringComparer.Ordinal));
        Assert.Contains("left undone: a data", prompt);
        Assert.Equal("", Assert.Single(await _store.ReadJobAsync("job1"), e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>().Partial);
    }

    [Fact]
    public async Task An_expired_claude_login_ends_the_ladder_and_the_next_repair_does_not_call_claude()
    {
        var calls = 0;
        var claude = new StubWorker("claude", (_, _) =>
        {
            calls++;
            return Task.FromResult(new WorkerResult(1, null, "Login expired", false, false, TimeSpan.Zero,
                FailureReason: WorkerFailures.ClaudeLoginExpired));
        });
        var options = Options.Create(new CapatazOptions());
        options.Value.Repair.Rung1Attempts = 0;
        options.Value.Repair.Rung2Attempts = 3;
        options.Value.Repair.MaxClaudeCalls = 3;
        var health = new WorkerHealthTracker(options, TimeProvider.System, null!, null!);
        var engine = Build.RepairEngine(
            new WorkerRegistry([]), claude, _worktrees, new Verifier(_worktrees), _store, _paths, options,
            policy: Build.ModelPolicy(_store, options, health: health), health: health, hub: _hub);

        var first = await engine.RepairAsync(Request("login1", "weak"), null, CancellationToken.None);
        var second = await engine.RepairAsync(Request("login2", "weak"), null, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal((WorkerFailures.ClaudeLoginExpired, WorkerFailures.ClaudeLoginExpired), (first.Cause, second.Cause));
        var finished = (await _store.ReadJobAsync("login1")).Single(e => e.Type == JobEventTypes.RepairFinished);
        Assert.Equal(WorkerFailures.ClaudeLoginExpired, finished.GetPayload<RepairFinished>().Reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Fixed_only_on_rung_2()
    {
        var engine = Engine(Bad("weak"), Fixer("claude"));

        var outcome = await engine.RepairAsync(Request("job2", "weak"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        Assert.Equal(1, outcome.ClaudeCalls);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.Equal(
            ["repair.started", "repair.finished", "escalation.started", "repair.started", "repair.finished"],
            await EventTypesAsync("job2"));
        var escalation = (await _store.ReadJobAsync("job2")).First(e => e.Type == JobEventTypes.EscalationStarted).GetPayload<EscalationStarted>();
        Assert.Equal(new EscalationStarted("subtask:s1", 1, 2, "claude"), escalation);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task Rung_1_is_skipped_when_its_worker_would_be_claude()
    {
        var engine = Engine(Bad("claude"), Fixer("claude"));

        var outcome = await engine.RepairAsync(Request("job-cl", "claude"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        Assert.Equal(1, outcome.ClaudeCalls);
        var started = Assert.Single(await _store.ReadJobAsync("job-cl"), e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>();
        Assert.Equal(2, started.Rung);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Not_fixed_needs_human_and_keeps_the_branch()
    {
        var engine = Engine(Bad("weak"), Bad("claude"));

        var outcome = await engine.RepairAsync(Request("job3", "weak"), null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("needs_human", outcome.Reason);
        Assert.Null(outcome.Commit);
        Assert.Equal(2, outcome.RungUsed);
        Assert.NotEmpty(outcome.LastOutput);
        var finished = (await _store.ReadJobAsync("job3")).Where(e => e.Type == JobEventTypes.RepairFinished).Select(e => e.GetPayload<RepairFinished>()).ToList();
        Assert.Equal(2, finished.Count);
        Assert.All(finished, f => Assert.False(f.Succeeded));
        await AssertNoWorktreesLeftAsync();
    }

    [Theory]
    [InlineData(true, "twin")]
    [InlineData(false, "dsh")] // without a third worker, the original one as before
    public async Task The_second_attempt_after_no_changes_only_goes_back_to_the_original_worker_without_another(bool withTwin, string second)
    {
        var capataz = new CapatazOptions();
        capataz.Repair.Rung2Attempts = 0;
        // Dearer than dsh, so only the exclusion of the original worker makes it the choice.
        capataz.Workers["twin"] = new WorkerEntryOptions { ModelFamily = "deepseek", CostRank = 15, CheapRepair = true };
        var options = Options.Create(capataz);
        string[] names = withTwin ? ["dsh", "codex", "twin"] : ["dsh", "codex"];
        var registry = new WorkerRegistry(names.Select(n => (IWorker)new FakeWorker(new FakeWorkerOptions { Name = n, MakeChanges = false })));
        var catalog = Build.WorkerCatalog(registry, options);
        var engine = Build.RepairEngine(
            registry, new FakeWorker(Bad("claude")), _worktrees, new Verifier(_worktrees), _store, _paths, options,
            policy: Build.ModelPolicy(_store, options, catalog: catalog), catalog: catalog);

        await engine.RepairAsync(
            Request("job1", "dsh") with { Kind = RepairKind.SubtaskNoChanges, FailureOutputTail = [] }, null, CancellationToken.None);

        var started = (await _store.ReadJobAsync("job1")).Where(e => e.Type == JobEventTypes.RepairStarted).Select(e => e.GetPayload<RepairStarted>().Worker);
        Assert.Equal(["codex", second], started);
    }

    private static WorkerResult SaysNoChange(string why) =>
        new(0, null, $"Checked the code.\n\nSTATUS: no_change - {why}", false, false, TimeSpan.Zero);

    [Fact]
    public async Task A_subtask_that_changed_nothing_succeeds_when_the_repairer_says_nothing_needs_to()
    {
        var worker = new StubWorker("fixer", (_, _) => Task.FromResult(SaysNoChange("it was already done")));

        var outcome = await Engine(worker, new FakeWorker(Bad("claude"))).RepairAsync(
            Request("job1", "fixer") with { Kind = RepairKind.SubtaskNoChanges, FailureOutputTail = [] }, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.NoChanges);
        Assert.Null(outcome.Commit);
        Assert.Equal(["repair.started", "repair.finished"], await EventTypesAsync("job1"));
        var finished = (await _store.ReadJobAsync("job1"))[^1].GetPayload<RepairFinished>();
        Assert.True(finished.Succeeded);
        Assert.Null(finished.Reason);
        Assert.Equal("it was already done", finished.Said);
    }

    [Fact]
    public async Task Two_workers_saying_nothing_needs_changing_end_the_repair_without_the_escalation()
    {
        var prompts = new List<string>();
        IWorker Says(string name, string why) => new StubWorker(name, (_, _) => Task.FromResult(SaysNoChange(why)), prompts.Add);
        var options = Options.Create(new CapatazOptions());
        var registry = new WorkerRegistry([Says("dsh", "the test is wrong"), Says("codex", "nothing to fix")]);
        var catalog = Build.WorkerCatalog(registry, options);
        var engine = Build.RepairEngine(
            registry, new FakeWorker(Fixer("claude")), _worktrees, new Verifier(_worktrees), _store, _paths, options,
            policy: Build.ModelPolicy(_store, options, catalog: catalog), catalog: catalog);

        var outcome = await engine.RepairAsync(Request("job1", "dsh"), null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("needs_human", outcome.Reason);
        Assert.Equal(0, outcome.ClaudeCalls);
        Assert.Contains("two workers said nothing needs changing", outcome.LastReason);
        var events = await _store.ReadJobAsync("job1");
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.EscalationStarted);
        var finished = events.Where(e => e.Type == JobEventTypes.RepairFinished).Select(e => e.GetPayload<RepairFinished>()).ToList();
        Assert.Equal(["no changes", "no changes"], finished.Select(f => f.Reason));
        Assert.Equal(["the test is wrong", "nothing to fix"], finished.Select(f => f.Said));
        Assert.Equal(2, prompts.Count);
        Assert.Contains("dsh: the test is wrong", prompts[1]);
    }

    [Fact]
    public async Task A_repair_after_a_loop_checks_existing_work_and_changes_strategy()
    {
        await _store.AppendAsync("task1", EventTypes.TaskFailed, new TaskFailed($"{WorkerFailures.Stuck}: repeated read"), new EventScope("job1", "s1"));
        string? prompt = null;
        var worker = new StubWorker("fixer", (_, _) =>
            Task.FromResult(new WorkerResult(0, null, null, false, false, TimeSpan.Zero)), p => prompt = p);

        await Engine(worker, new FakeWorker(Bad("claude")), o => o.Rung2Attempts = 0).RepairAsync(
            Request("job1", "fixer") with { Kind = RepairKind.SubtaskMaxSteps, FailureOutputTail = [] }, null, CancellationToken.None);

        Assert.Contains("kept repeating the same actions", prompt);
        Assert.DoesNotContain("partial changes", prompt);
    }

    [Fact]
    public async Task A_loop_allows_one_recovery_even_after_reopening_the_job()
    {
        await _store.AppendAsync("task1", EventTypes.TaskFailed, new TaskFailed("stuck_loop: repeated read"), new EventScope("job1", "s1"));
        var request = Request("job1", "fixer") with { Kind = RepairKind.SubtaskMaxSteps, FailureOutputTail = [] };
        var first = Engine(Bad("fixer"), Bad("claude"), o => o.Rung1Attempts = 3);
        await first.RepairAsync(request, null, CancellationToken.None);
        var resumed = await Engine(Bad("fixer"), Bad("claude")).RepairAsync(request, null, CancellationToken.None);
        Assert.Contains("already attempted", resumed.LastReason);
        Assert.Single((await EventTypesAsync("job1")), type => type == JobEventTypes.RepairStarted);
    }

    [Fact]
    public async Task Cancelled_attempt_records_repair_finished_and_rethrows()
    {
        var slow = new FakeWorker(new FakeWorkerOptions { Name = "slow", Delay = TimeSpan.FromSeconds(30) });
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = Engine(
            new StubWorker("slow", (directory, ct) =>
            {
                var work = slow.RunAsync(directory, "prompt", TimeSpan.FromMinutes(1), _ => ValueTask.CompletedTask, ct);
                running.TrySetResult();
                return work;
            }),
            new FakeWorker(Bad("claude")));
        using var cts = new CancellationTokenSource();

        var repair = engine.RepairAsync(Request("job-cancel", "slow"), null, cts.Token);
        await running.Task.WaitAsync(TestTimeouts.Flow);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair);
        Assert.Equal(["repair.started", "repair.finished"], await EventTypesAsync("job-cancel"));
        var finished = (await _store.ReadJobAsync("job-cancel"))[^1].GetPayload<RepairFinished>();
        Assert.False(finished.Succeeded);
        Assert.Equal("cancelled", finished.Reason);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task Cancelled_attempt_keeps_the_partial_tokens_and_cost()
    {
        var usage = new TokenUsage(10, 0, 0, 5, 0);
        var engine = Engine(
            new StubWorker("partial", (_, _) => Task.FromResult(
                new WorkerResult(-1, usage, null, TimedOut: false, Cancelled: true, TimeSpan.Zero, EstimatedCostUsd: 0.5m))),
            new FakeWorker(Bad("claude")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.RepairAsync(Request("job-partial", "partial"), null, CancellationToken.None));

        var finished = (await _store.ReadJobAsync("job-partial"))[^1].GetPayload<RepairFinished>();
        Assert.False(finished.Succeeded);
        Assert.Equal("cancelled", finished.Reason);
        Assert.Equal(usage, finished.Tokens);
        Assert.Equal(0.5m, finished.CostUsd);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Claude_call_budget_is_per_job()
    {
        var engine = Engine(Bad("weak"), Bad("claude"), r => { r.Rung2Attempts = 3; r.MaxClaudeCalls = 1; });

        var first = await engine.RepairAsync(Request("job4", "weak"), null, CancellationToken.None);
        Assert.False(first.Succeeded);
        Assert.Equal(1, first.ClaudeCalls);
        var rung2 = (await _store.ReadJobAsync("job4")).Where(e => e.Type == JobEventTypes.RepairStarted).Select(e => e.GetPayload<RepairStarted>()).Count(s => s.Rung == 2);
        Assert.Equal(1, rung2);

        // The budget is spent for this job: no more escalation, even on another repair.
        var second = await engine.RepairAsync(Request("job4", "weak"), null, CancellationToken.None);
        Assert.False(second.Succeeded);
        Assert.Equal(0, second.ClaudeCalls);
        Assert.Equal(1, (await EventTypesAsync("job4")).Count(t => t == JobEventTypes.EscalationStarted));

        // Another job has its own budget.
        var other = await engine.RepairAsync(Request("job4b", "weak"), null, CancellationToken.None);
        Assert.Equal(1, other.ClaudeCalls);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_restarted_engine_respects_the_claude_call_limit_of_the_log()
    {
        Action<RepairOptions> oneCall = r => r.MaxClaudeCalls = 1;
        var first = await Engine(Bad("weak"), Bad("claude"), oneCall)
            .RepairAsync(Request("job-restart", "weak"), null, CancellationToken.None);
        Assert.Equal(1, first.ClaudeCalls);

        // A new engine on the same log, as after a server restart.
        var second = await Engine(Bad("weak"), Fixer("claude"), oneCall)
            .RepairAsync(Request("job-restart", "weak"), null, CancellationToken.None);

        Assert.False(second.Succeeded);
        Assert.Equal(0, second.ClaudeCalls);
        Assert.Equal(1, second.RungUsed);
        var escalated = (await _store.ReadJobAsync("job-restart"))
            .Where(e => e.Type == JobEventTypes.RepairStarted)
            .Select(e => e.GetPayload<RepairStarted>())
            .Count(s => s.Rung == 2);
        Assert.Equal(1, escalated);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Zero_budget_never_calls_claude()
    {
        var engine = Engine(Bad("weak"), Fixer("claude"), r => r.MaxClaudeCalls = 0);

        var outcome = await engine.RepairAsync(Request("job5", "weak"), null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("needs_human", outcome.Reason);
        Assert.Equal(0, outcome.ClaudeCalls);
        Assert.Equal(1, outcome.RungUsed);
        Assert.DoesNotContain(JobEventTypes.EscalationStarted, await EventTypesAsync("job5"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Conflict_is_resolved_by_the_worker_in_the_integration_branch()
    {
        // Two branches changing the same file; integration already has the first.
        foreach (var (branch, content) in new[] { ("capataz/x", "x\n"), ("capataz/y", "y\n") })
        {
            var p = Path.Combine(_data.Path, branch.Replace('/', '_'));
            await _worktrees.CreateBranchWorktreeAsync(_repo.Path, p, branch, _repo.InitialCommit);
            await File.WriteAllTextAsync(Path.Combine(p, "same.txt"), content);
            await _worktrees.CommitAllAsync(p, "change");
            await _worktrees.RemoveWorktreeAsync(_repo.Path, p);
        }
        var integ = Path.Combine(_data.Path, "integ");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, integ, "capataz/integration", _repo.InitialCommit);
        Assert.Empty(await _worktrees.StartMergeAsync(integ, "capataz/x"));
        await _worktrees.CommitMergeAsync(integ, "merge x");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, integ);

        var resolver = new FakeWorkerOptions { Name = "resolver", FileName = "same.txt", Content = "resolved\n" };
        var engine = Engine(resolver, Bad("claude"));
        var request = new RepairRequest(
            "job6", null, RepairKind.IntegrationConflict, _repo.Path, "capataz/integration", "Merge everything", "resolver",
            "", [], [], ["same.txt"], "capataz/y");

        var outcome = await engine.RepairAsync(request, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var parents = (await _repo.Git.RunCheckedAsync(_repo.Path, ["rev-list", "--parents", "-n", "1", "capataz/integration"])).Trim().Split(' ');
        Assert.Equal(3, parents.Length);
        Assert.Equal(outcome.Commit, parents[0]);
        var started = (await _store.ReadJobAsync("job6")).First().GetPayload<RepairStarted>();
        Assert.Equal(new RepairStarted("integration", 1, 1, "resolver", "merge_conflict"), started with { Route = null });
    }

    private const string ToolCallLine = """{"type":"tool_call","tool":"Read","input":{"file_path":"build.txt"}}""";

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_worker_stuck_in_a_loop_is_stopped_and_the_ladder_goes_on()
    {
        var looper = new ScriptedWorker("looper", [.. Enumerable.Repeat(ToolCallLine, 6)], fix: false, hang: true);
        var engine = Engine(looper, new FakeWorker(Fixer("claude")));

        var outcome = await engine.RepairAsync(Request("job-stuck", "looper"), null, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        var first = (await _store.ReadJobAsync("job-stuck")).First(e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>();
        Assert.False(first.Succeeded);
        Assert.StartsWith(WorkerFailures.Stuck, first.Reason);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Process_slots_serialize_repairs()
    {
        // A second subtask branch, so two repairs can run at once.
        const string other = "capataz/job-test/s2";
        var seed = Path.Combine(_data.Path, "seed2");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, seed, other, _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(seed, "build.txt"), "broken\n");
        await _worktrees.CommitAllAsync(seed, "subtask work");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, seed);

        var active = 0;
        var peak = 0;
        var worker = new StubWorker("slow", async (directory, ct) =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < now && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            await Task.Delay(250, ct);
            await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "FIXED\n", ct);
            Interlocked.Decrement(ref active);
            return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero);
        });
        var engine = Build.RepairEngine(
            new WorkerRegistry([worker]), new FakeWorker(Bad("claude")), _worktrees, new Verifier(_worktrees), _store, _paths,
            Options.Create(new CapatazOptions()), slots: new ProcessSlots(1));

        var first = engine.RepairAsync(Request("job-slot-1", "slow"), null, CancellationToken.None);
        var second = engine.RepairAsync(Request("job-slot-2", "slow") with { SubtaskId = "s2", Branch = other }, null, CancellationToken.None);
        var outcomes = await Task.WhenAll(first, second).WaitAsync(TestTimeouts.Flow);

        Assert.All(outcomes, o => Assert.True(o.Succeeded));
        Assert.Equal(1, peak);
    }

    private RepairEngine RaceEngine(IReadOnlyList<IWorker> cheap, bool race, IWorker? escalation = null)
    {
        var capataz = new CapatazOptions();
        capataz.Repair.CleanCrossFamilyReset = false;
        capataz.Repair.CrossModelRung1 = false;
        capataz.Repair.RaceAfterRung2 = race;
        var registry = new WorkerRegistry(cheap);
        var catalog = Build.WorkerCatalog(registry, Options.Create(capataz));
        return Build.RepairEngine(
            registry, escalation ?? new FakeWorker(Bad("claude")), _worktrees, new Verifier(_worktrees), _store, _paths,
            Options.Create(capataz), policy: Build.ModelPolicy(_store, Options.Create(capataz), catalog: catalog), catalog: catalog);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task After_a_failed_escalation_two_families_race_and_the_passing_one_wins()
    {
        // Each contestant must see the other running: the race is parallel.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        async Task MeetAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref running) == 2)
                both.TrySetResult();
            await both.Task.WaitAsync(TestTimeouts.Flow, ct);
        }
        var dshCalls = 0;
        string? dshFound = null, dshPrompt = null, codexFound = null, codexPrompt = null;
        var dsh = new StubWorker("dsh", async (directory, ct) =>
        {
            // Rung 1 fails alone; its race attempt fails too.
            if (Interlocked.Increment(ref dshCalls) > 1)
                await MeetAsync(ct);
            dshFound = await File.ReadAllTextAsync(Path.Combine(directory, "build.txt"), ct);
            await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "still broken\n", ct);
            return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero, 0.01m);
        }, p => dshPrompt = p);
        var codex = new StubWorker("codex", async (directory, ct) =>
        {
            await MeetAsync(ct);
            codexFound = await File.ReadAllTextAsync(Path.Combine(directory, "build.txt"), ct);
            await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "FIXED\n", ct);
            return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero, 0.02m);
        }, p => codexPrompt = p);
        var engine = RaceEngine([dsh, codex], race: true);

        var outcome = await engine.RepairAsync(Request("job-race", "dsh"), null, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(outcome.Succeeded);
        Assert.Equal(RepairEngine.RaceRung, outcome.RungUsed);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.Contains("FIXED", await _repo.Git.RunCheckedAsync(_repo.Path, ["show", $"{Branch}:build.txt"]));
        Assert.Equal(0.04m, outcome.CostUsd);
        // One goes on with the work of the ladder; the other starts over, told what failed.
        Assert.Equal(("still broken", "broken"), (dshFound?.Trim(), codexFound?.Trim()));
        Assert.Contains("surgical", dshPrompt);
        Assert.Contains("clean alternative", codexPrompt);
        Assert.Contains("## Dead ends", codexPrompt);
        var events = await _store.ReadJobAsync("job-race");
        var escalations = events.Where(e => e.Type == JobEventTypes.EscalationStarted).Select(e => e.GetPayload<EscalationStarted>()).ToList();
        Assert.Equal((2, RepairEngine.RaceRung, "dsh+codex"), (escalations[^1].FromRung, escalations[^1].ToRung, escalations[^1].Worker));
        var raced = events.Where(e => e.Type == JobEventTypes.RepairStarted).Select(e => e.GetPayload<RepairStarted>())
            .Where(r => r.Rung == RepairEngine.RaceRung).ToList();
        Assert.Equal(["codex", "dsh"], raced.Select(r => r.Worker).Order());
        Assert.All(raced, r => Assert.Equal(RouteReasons.RepairRace, r.Route?.Reason));
        Assert.False(await _worktrees.BranchExistsAsync(_repo.Path, Branch + "-race-1"));
        Assert.False(await _worktrees.BranchExistsAsync(_repo.Path, Branch + "-race-2"));
        await AssertNoWorktreesLeftAsync();
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("general", true)]
    [InlineData("code", false)]
    public async Task A_repair_gets_the_text_attachments_of_the_project_except_for_code(string kind, bool gets)
    {
        var workspaces = Build.SqliteWorkspaceStore(new PooledDbContextFactory<CapatazDbContext>(
            new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options));
        var workspace = (await workspaces.CreateAsync(new WorkspaceUpsert("Projeto"))).Workspace.Id;
        var stored = await new WorkspaceFileStore(_paths, Options.Create(new CapatazOptions())).SaveTextFileAsync(workspace, "vendas.csv", "a;b");
        await workspaces.AddContextItemAsync(workspace, new WorkspaceContextItemCreate(WorkspaceContextKinds.File, "Vendas", stored, false));
        var jobId = $"job-{kind}";
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated, new JobCreated(
            _repo.Path, "Resuma", null, null, ["fixer"], "HEAD", _repo.InitialCommit, false, WorkspaceId: workspace, Kind: kind));
        string? prompt = null;
        string? read = null;
        var worker = new StubWorker("fixer", async (folder, ct) =>
        {
            var file = Path.Combine(folder, WorkspaceAttachments.Folder, "vendas.csv");
            read = File.Exists(file) ? await File.ReadAllTextAsync(file, ct) : null;
            await File.WriteAllTextAsync(Path.Combine(folder, "build.txt"), "FIXED\n", ct);
            return new WorkerResult(0, null, "done", TimedOut: false, Cancelled: false, TimeSpan.Zero);
        }, p => prompt = p);
        var engine = Build.RepairEngine(new WorkerRegistry([worker]), new FakeWorker(Bad("claude")), _worktrees,
            new Verifier(_worktrees), _store, _paths, Options.Create(new CapatazOptions()), workspaces: workspaces);

        Assert.True((await engine.RepairAsync(Request(jobId, "fixer"), null, CancellationToken.None)).Succeeded);

        Assert.Equal(gets ? "a;b" : null, read);
        Assert.Equal(gets, prompt!.Contains(".capataz/anexos/vendas.csv"));
    }

    /// <summary>Emits its lines like a CLI would, then optionally writes the fix, or waits until it is stopped.</summary>
    private sealed class ScriptedWorker(string name, string[] lines, bool fix = false, bool hang = false) : IWorker
    {
        public string Name => name;

        public async Task<WorkerResult> RunAsync(
            string workingDirectory,
            string prompt,
            TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken,
            WorkerSettings? settings = null)
        {
            foreach (var line in lines)
                await onProgress(new OutputLine(OutputStream.StdOut, line));
            if (hang)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            if (fix)
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, "build.txt"), "FIXED\n", cancellationToken);
            return new WorkerResult(0, null, "done", TimedOut: false, Cancelled: false, TimeSpan.Zero);
        }
    }

    private sealed class StubWorker(
        string name, Func<string, CancellationToken, Task<WorkerResult>> run, Action<string>? onPrompt = null) : IWorker
    {
        public string Name => name;

        public Task<WorkerResult> RunAsync(
            string workingDirectory,
            string prompt,
            TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken,
            WorkerSettings? settings = null)
        {
            onPrompt?.Invoke(prompt);
            return run(workingDirectory, cancellationToken);
        }
    }

    /// <summary>
    /// Commits a fake <c>dotnet</c> test runner to the branch. It logs each invocation ("fast" when the command carries
    /// the <c>--filter</c> of a narrowed run, "full" otherwise) and passes or fails the narrowed run as asked.
    /// </summary>
    private async Task<string> TestRunnerAsync(bool fastPasses, string fastSays = "narrowed")
    {
        var seed = Path.Combine(_data.Path, "seed-runner");
        await _worktrees.CreateWorktreeOnBranchAsync(_repo.Path, seed, Branch);
        var fastExit = fastPasses ? "0" : "1";
        string name;
        string content;
        if (OperatingSystem.IsWindows())
        {
            name = "dotnet.cmd";
            content =
                "@echo off\r\n" +
                "set LOG=%~2\r\n" +
                "echo %* | findstr /c:\"--filter\" >nul\r\n" +
                "if errorlevel 1 goto full\r\n" +
                "echo fast>>\"%LOG%\"\r\n" +
                $"echo {fastSays}\r\n" +
                $"exit /b {fastExit}\r\n" +
                ":full\r\n" +
                "echo full>>\"%LOG%\"\r\n" +
                "exit /b 0\r\n";
        }
        else
        {
            name = "dotnet";
            content =
                "#!/bin/sh\n" +
                "log=\"$2\"\n" +
                "case \"$*\" in\n" +
                $"  *--filter*) echo fast >> \"$log\"; echo '{fastSays}'; exit {fastExit} ;;\n" +
                "  *) echo full >> \"$log\"; exit 0 ;;\n" +
                "esac\n";
        }
        var path = Path.Combine(seed, name);
        await File.WriteAllTextAsync(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await _worktrees.CommitAllAsync(seed, "fake test runner");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, seed);
        return OperatingSystem.IsWindows() ? @".\dotnet" : "./dotnet";
    }

    private RepairRequest IntegrationRequest(string jobId, string runner, string calls) => new(
        jobId, "s1", RepairKind.IntegrationTest, _repo.Path, Branch, "Make the tests pass", "fixer",
        $"{runner} test \"{calls}\"", ["build.txt"], ["Failed Suite.Class.ShouldPass"], [], null);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Integration_test_repair_fails_fast_without_running_the_full_suite_when_the_failed_tests_still_fail()
    {
        var runner = await TestRunnerAsync(fastPasses: false);
        var calls = Path.Combine(_data.Path, "calls-fail.txt");
        var engine = Engine(Fixer("fixer"), Bad("claude"));

        var outcome = await engine.RepairAsync(IntegrationRequest("job-fast-fail", runner, calls), null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("needs_human", outcome.Reason);
        var ran = await File.ReadAllLinesAsync(calls);
        Assert.Contains("fast", ran);
        Assert.DoesNotContain("full", ran);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Part_of_the_tests_failing_less_is_not_taken_for_progress()
    {
        var runner = await TestRunnerAsync(fastPasses: false, "Failed Suite.Class.ShouldPass Failed:     1, Passed:     0");
        var prompts = new List<string>();
        var worker = new StubWorker("fixer", async (worktree, ct) =>
        {
            await File.WriteAllTextAsync(Path.Combine(worktree, "build.txt"), $"{prompts.Count}\n", ct);
            return new WorkerResult(0, null, null, false, false, TimeSpan.Zero);
        }, prompts.Add);
        var engine = Engine(worker, new FakeWorker(Bad("claude")), o => { o.Rung1Attempts = 2; o.Rung2Attempts = 0; });

        await engine.RepairAsync(IntegrationRequest("job-fast-part", runner, Path.Combine(_data.Path, "calls-part.txt")) with
        {
            FailureOutputTail = ["Failed Suite.Class.ShouldPass", "Failed:     3, Passed:     9"],
        }, null, CancellationToken.None);

        Assert.Equal(2, prompts.Count);
        Assert.DoesNotContain("Verified progress", prompts[1]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Integration_test_repair_confirms_with_the_full_suite_when_the_failed_tests_pass()
    {
        var runner = await TestRunnerAsync(fastPasses: true);
        var calls = Path.Combine(_data.Path, "calls-pass.txt");
        var engine = Engine(Fixer("fixer"), Bad("claude"));

        var outcome = await engine.RepairAsync(IntegrationRequest("job-fast-pass", runner, calls), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RungUsed);
        Assert.Equal(["fast", "full"], await File.ReadAllLinesAsync(calls));
        await AssertNoWorktreesLeftAsync();
    }
}
