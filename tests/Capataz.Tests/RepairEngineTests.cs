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
        _worktrees = new WorktreeManager(_repo.Git);
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();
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

    private RepairEngine Engine(IWorker rung1, IWorker claude, Action<RepairOptions>? configure = null, TrajectoryOptions? trajectory = null)
    {
        var capataz = new CapatazOptions();
        if (trajectory is not null)
            capataz.Trajectory = trajectory;
        // The default is on; the tests that do not ask for the reset keep the failed attempt in place.
        capataz.Repair.CleanCrossFamilyReset = false;
        configure?.Invoke(capataz.Repair);
        return new RepairEngine(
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
        (await _store.ReadJobAsync(jobId)).Select(e => e.Type).ToList();

    private async Task AssertNoWorktreesLeftAsync()
    {
        Assert.Empty(Directory.GetDirectories(_paths.WorktreesDirectory).Where(d => Path.GetFileName(d).StartsWith("repair-", StringComparison.Ordinal)));
        Assert.Empty(Directory.GetDirectories(_paths.VerifyDirectory));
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
    public async Task Trigger_is_no_changes_for_empty_work_and_build_failed_for_real_build_failure()
    {
        var engine = Engine(Fixer("fixer"), Bad("claude"));
        var noChanges = new RepairRequest(
            "job-nc", "s1", RepairKind.SubtaskNoChanges, _repo.Path, Branch, "Make the build pass", "fixer", VerifyCommand,
            [], [], [], null);
        await engine.RepairAsync(noChanges, null, CancellationToken.None);
        var nc = (await _store.ReadJobAsync("job-nc")).First(e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>();
        Assert.Equal("no_changes", nc.Trigger);

        await engine.RepairAsync(Request("job-bf", "fixer"), null, CancellationToken.None);
        var bf = (await _store.ReadJobAsync("job-bf")).First(e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>();
        Assert.Equal("build_failed", bf.Trigger);
    }

    [Fact]
    public async Task Max_steps_repair_verifies_partial_work_from_a_step_limited_attempt()
    {
        var stopped = Fixer("fixer");
        stopped.StepLimitHit = true;
        var engine = Engine(stopped, Bad("claude"));
        var request = new RepairRequest(
            "job-ms", "s1", RepairKind.SubtaskMaxSteps, _repo.Path, Branch, "Make the build pass", "fixer", VerifyCommand,
            [], [], [], null);

        var outcome = await engine.RepairAsync(request, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RungUsed);
        var started = (await _store.ReadJobAsync("job-ms")).First(e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>();
        Assert.Equal("max_steps", started.Trigger);
        Assert.Contains("ran out of steps", RepairPrompt.Build(request, [], []));
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task Repair_that_changes_a_manifest_gets_its_lockfile_synced_before_verification()
    {
        // The branch has a lockfile; the repair worker edits the manifest; only a synced lockfile passes verification.
        var seed = Path.Combine(_data.Path, "seed-lock");
        await _worktrees.CreateWorktreeOnBranchAsync(_repo.Path, seed, Branch);
        await File.WriteAllTextAsync(Path.Combine(seed, "deps.lock"), "old\n");
        await _worktrees.CommitAllAsync(seed, "lockfile");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, seed);

        var verify = OperatingSystem.IsWindows() ? "findstr /c:FIXED deps.lock" : "grep -q FIXED deps.lock";
        var engine = new RepairEngine(
            new WorkerRegistry([new FakeWorker(new FakeWorkerOptions { Name = "fixer", FileName = "deps.txt", Content = "FIXED\n" })]),
            new FakeWorker(Bad("claude")), _worktrees, new Verifier(_worktrees), _store, _paths, Options.Create(new CapatazOptions()),
            dependencySync: new DependencySync(TestDependencySync.Options, _worktrees));
        var request = new RepairRequest("job-deps", "s1", RepairKind.SubtaskBuild, _repo.Path, Branch, "Add the dependency", "fixer", verify,
            [], ["npm ci: lockfile out of sync"], [], null);

        var outcome = await engine.RepairAsync(request, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RungUsed);
        Assert.Equal("FIXED", (await _repo.Git.RunCheckedAsync(_repo.Path, ["show", $"{Branch}:deps.lock"])).Trim());
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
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
    public async Task A_repair_attempt_records_the_quota_delta_of_its_call()
    {
        var quota = new Capataz.Core.Budget.QuotaDelta("claude", 0.30, 0.34, 0.05, 0.06, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        var engine = Engine(
            new StubWorker("metered", (_, _) => Task.FromResult(
                new WorkerResult(0, null, "Nothing to do.", TimedOut: false, Cancelled: false, TimeSpan.Zero, Quota: quota))),
            new FakeWorker(Bad("claude")));

        await engine.RepairAsync(Request("job-quota", "metered"), null, CancellationToken.None);

        var first = (await _store.ReadJobAsync("job-quota")).First(e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>();
        Assert.Equal("metered", first.Worker);
        Assert.Equal(quota, first.Quota);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task Worker_exception_is_a_failed_attempt()
    {
        var engine = Engine(
            new StubWorker("broken", (_, _) => throw new InvalidOperationException("boom")),
            new FakeWorker(Fixer("claude")));

        var outcome = await engine.RepairAsync(Request("job-broken", "broken"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        var first = (await _store.ReadJobAsync("job-broken")).First(e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>();
        Assert.False(first.Succeeded);
        Assert.Equal("worker error: boom", first.Reason);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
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

    [Fact]
    public async Task Rung_1_tries_cross_model_cheap_worker_before_escalating_to_claude()
    {
        var capataz = new CapatazOptions();
        capataz.Repair.Rung1Attempts = 1;
        capataz.Repair.CrossModelRung1 = true;
        var registry = new WorkerRegistry([
            new FakeWorker(Bad("dsh")),
            new FakeWorker(Fixer("codex")),
        ]);
        var catalog = new WorkerCatalog(registry, Options.Create(capataz));
        var policy = new ModelPolicy(_store, Options.Create(capataz), catalog: catalog);
        var engine = new RepairEngine(
            registry,
            new FakeWorker(Fixer("claude")),
            _worktrees,
            new Verifier(_worktrees),
            _store,
            _paths,
            Options.Create(capataz),
            policy: policy);

        var outcome = await engine.RepairAsync(Request("job-cross", "dsh"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RungUsed);
        Assert.Equal(0, outcome.ClaudeCalls);
        var started = (await _store.ReadJobAsync("job-cross"))
            .Where(e => e.Type == JobEventTypes.RepairStarted)
            .Select(e => e.GetPayload<RepairStarted>())
            .ToList();
        Assert.Equal(2, started.Count);
        Assert.Equal("dsh", started[0].Worker);
        Assert.Equal("codex", started[1].Worker);
        Assert.Equal(RouteReasons.CrossModelRepair, started[1].Route?.Reason);
        await AssertNoWorktreesLeftAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cross_family_attempt_resets_the_failed_one_only_when_configured(bool reset)
    {
        var prompt = "";
        var escalation = new StubWorker("claude", async (directory, ct) =>
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "FIXED\n", ct);
            return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero);
        }, p => prompt = p);
        var engine = Engine(
            new FakeWorker(new FakeWorkerOptions { Name = "weak", FileName = "junk.txt", Content = "wrong idea\n" }),
            escalation,
            r => r.CleanCrossFamilyReset = reset);

        var outcome = await engine.RepairAsync(Request("job-reset", "weak"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        var files = (await _repo.Git.RunCheckedAsync(_repo.Path, ["ls-tree", "--name-only", Branch]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(!reset, files.Contains("junk.txt"));
        Assert.Equal(reset, prompt.Contains("diagnostic only", StringComparison.Ordinal));
        Assert.Equal(reset, prompt.Contains("+wrong idea", StringComparison.Ordinal));
        await AssertNoWorktreesLeftAsync();
    }

    private const string ToolCallLine = """{"type":"tool_call","tool":"Read","input":{"file_path":"build.txt"}}""";

    [Fact]
    public async Task Repair_streams_worker_output_activity_and_verify_output_live()
    {
        var engine = Engine(new ScriptedWorker("streamer", [ToolCallLine, "plain line"], fix: true), new FakeWorker(Bad("claude")));
        using var subscription = _hub.SubscribeJob("job-stream");
        var request = Request("job-stream", "streamer") with { VerifyCommand = $"echo verify-ran && {VerifyCommand}" };

        var outcome = await engine.RepairAsync(request, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var live = new List<StreamEvent>();
        while (subscription.Reader.TryRead(out var e))
        {
            if (!e.Durable)
                live.Add(e);
        }
        Assert.All(live, e => Assert.Equal(("job-stream", "s1"), (e.JobId, e.SubtaskId)));
        Assert.Contains(live, e => e.Type == EventTypes.WorkerOutput && e.Data.GetProperty("line").GetString() == "plain line");
        var activity = Assert.Single(live, e => e.Type == EventTypes.WorkerActivity);
        Assert.Equal("Read", activity.Data.GetProperty("tool").GetString());
        Assert.Equal("build.txt", activity.Data.GetProperty("target").GetString());
        Assert.Contains(live, e => e.Type == EventTypes.VerifyOutput && e.Data.GetProperty("line").GetString()!.Contains("verify-ran"));
        // The raw worker output goes to the log file of the repair, like a task's.
        Assert.Contains("plain line", await File.ReadAllTextAsync(Directory.GetFiles(_paths.LogsDirectory, "repair-*.jsonl").Single()));
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task Repair_sets_the_worktree_up_before_the_worker_runs()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "local.env"), "SECRET=1\n");
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, RepoConfigFileName), """{"copyFiles":["local.env"]}""");
        var sawCopy = false;
        var engine = Engine(
            new StubWorker("fixer", async (directory, ct) =>
            {
                sawCopy = File.Exists(Path.Combine(directory, "local.env"));
                await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "FIXED\n", ct);
                return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero);
            }),
            new FakeWorker(Bad("claude")));

        var outcome = await engine.RepairAsync(Request("job-setup", "fixer"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.True(sawCopy);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task A_failed_worktree_setup_fails_the_attempt_without_running_the_worker()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, RepoConfigFileName), """{"setupCommand":"exit 1"}""");
        var ran = false;
        var engine = Engine(
            new StubWorker("fixer", (_, _) =>
            {
                ran = true;
                return Task.FromResult(new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero));
            }),
            new FakeWorker(Fixer("claude")));

        var outcome = await engine.RepairAsync(Request("job-setup-fail", "fixer"), null, CancellationToken.None);

        Assert.False(ran);
        Assert.False(outcome.Succeeded);
        var finished = (await _store.ReadJobAsync("job-setup-fail")).Where(e => e.Type == JobEventTypes.RepairFinished)
            .Select(e => e.GetPayload<RepairFinished>()).ToList();
        Assert.NotEmpty(finished);
        Assert.All(finished, f => Assert.StartsWith("worktree setup failed", f.Reason));
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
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
    public async Task A_worker_without_progress_is_cut_by_the_trajectory_rule_and_the_ladder_goes_on()
    {
        // Distinct reads, so the loop detector stays quiet; only the trajectory rule can stop it.
        var wanderer = new ScriptedWorker("wanderer",
            [.. Enumerable.Range(0, 6).Select(i => $$$"""{"type":"tool_call","tool":"Read","input":{"file_path":"f{{{i}}}.txt"}}""")],
            fix: false, hang: true);
        var engine = Engine(wanderer, new FakeWorker(Fixer("claude")),
            trajectory: new TrajectoryOptions { EarlyEscalate = true, MaxCallsWithoutFileChange = 4 });

        var outcome = await engine.RepairAsync(Request("job-wander", "wanderer"), null, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        var first = (await _store.ReadJobAsync("job-wander")).First(e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>();
        Assert.False(first.Succeeded);
        Assert.StartsWith($"{WorkerFailures.Stuck}: no progress: 4 tool calls", first.Reason);
        await AssertNoWorktreesLeftAsync();
    }

    [Fact]
    public async Task The_planned_model_and_effort_of_the_repaired_worker_reach_the_policy()
    {
        var engine = Engine(Fixer("fixer"), Bad("claude"));
        var request = Request("job-model", "fixer") with { Model = "model-x", Effort = "high" };

        var outcome = await engine.RepairAsync(request, null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var route = (await _store.ReadJobAsync("job-model")).First(e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>().Route;
        Assert.Equal(("model-x", "high"), (route!.PlannedModel, route.PlannedEffort));
    }

    [Fact]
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
        var engine = new RepairEngine(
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
        var catalog = new WorkerCatalog(registry, Options.Create(capataz));
        return new RepairEngine(
            registry, escalation ?? new FakeWorker(Bad("claude")), _worktrees, new Verifier(_worktrees), _store, _paths,
            Options.Create(capataz), policy: new ModelPolicy(_store, Options.Create(capataz), catalog: catalog), catalog: catalog);
    }

    [Fact]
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
        var dsh = new StubWorker("dsh", async (directory, ct) =>
        {
            // Rung 1 fails alone; its race attempt fails too.
            if (Interlocked.Increment(ref dshCalls) > 1)
                await MeetAsync(ct);
            await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "still broken\n", ct);
            return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero, 0.01m);
        });
        var codex = new StubWorker("codex", async (directory, ct) =>
        {
            await MeetAsync(ct);
            await File.WriteAllTextAsync(Path.Combine(directory, "build.txt"), "FIXED\n", ct);
            return new WorkerResult(0, null, null, TimedOut: false, Cancelled: false, TimeSpan.Zero, 0.02m);
        });
        var engine = RaceEngine([dsh, codex], race: true);

        var outcome = await engine.RepairAsync(Request("job-race", "dsh"), null, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(outcome.Succeeded);
        Assert.Equal(RepairEngine.RaceRung, outcome.RungUsed);
        Assert.Equal(outcome.Commit, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        Assert.Contains("FIXED", await _repo.Git.RunCheckedAsync(_repo.Path, ["show", $"{Branch}:build.txt"]));
        Assert.Equal(0.04m, outcome.CostUsd);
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

    [Fact]
    public async Task Without_the_option_or_a_second_family_there_is_no_race()
    {
        var off = await RaceEngine([new FakeWorker(Bad("dsh")), new FakeWorker(Fixer("codex"))], race: false)
            .RepairAsync(Request("job-race-off", "dsh"), null, CancellationToken.None);
        var alone = await RaceEngine([new FakeWorker(Bad("dsh"))], race: true)
            .RepairAsync(Request("job-race-alone", "dsh"), null, CancellationToken.None);

        Assert.False(off.Succeeded);
        Assert.False(alone.Succeeded);
        foreach (var job in new[] { "job-race-off", "job-race-alone" })
            Assert.DoesNotContain(await _store.ReadJobAsync(job),
                e => e.Type == JobEventTypes.RepairStarted && e.GetPayload<RepairStarted>().Rung == RepairEngine.RaceRung);
    }

    [Fact]
    public async Task A_rung_1_skipped_by_its_expected_value_is_recorded_with_the_escalation()
    {
        var value = new RepairValue("fixer", 10, 0.1, 0.01, 0.9, 0.05, 0.5, 8.4, 8.95, SkipRung1: true);
        var engine = new RepairEngine(
            new WorkerRegistry([new FakeWorker(Fixer("fixer"))]), new FakeWorker(Fixer("claude")), _worktrees, new Verifier(_worktrees),
            _store, _paths, Options.Create(new CapatazOptions()), policy: new ValuePolicy(value));

        var outcome = await engine.RepairAsync(Request("job-ev", "fixer"), null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.RungUsed);
        var events = await _store.ReadJobAsync("job-ev");
        Assert.Equal(value, Assert.Single(events, e => e.Type == JobEventTypes.EscalationStarted).GetPayload<EscalationStarted>().Value);
        Assert.Equal(2, Assert.Single(events, e => e.Type == JobEventTypes.RepairStarted).GetPayload<RepairStarted>().Rung);
    }

    /// <summary>Skips rung 1 for the given reckoning and lets rung 2 go once.</summary>
    private sealed class ValuePolicy(RepairValue value) : IModelPolicy
    {
        public Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct)
        {
            var route = new RouteResolution("repair", request.PlannedWorker, null, null, request.PlannedWorker, null, null, request.PlannedReason);
            return Task.FromResult(request.Rung == 1
                ? new PolicyChoice(false, route, "escalating is worth more", value)
                : new PolicyChoice(request.Attempt == 1, route));
        }
    }

    private const string RepoConfigFileName = ".capataz.json";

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

    [Fact]
    public async Task No_changes_repair_rejects_trivial_html_comment_diff_and_resets_branch()
    {
        var seedPath = Path.Combine(_data.Path, "seed-doc");
        await _worktrees.CreateBranchWorktreeAsync(_repo.Path, seedPath, Branch, await _worktrees.ResolveCommitAsync(_repo.Path, Branch) ?? _repo.InitialCommit);
        await File.WriteAllTextAsync(Path.Combine(seedPath, "plan.md"), "# Plan\n");
        await _worktrees.CommitAllAsync(seedPath, "add plan doc");
        await _worktrees.RemoveWorktreeAsync(_repo.Path, seedPath);

        var before = await _worktrees.ResolveCommitAsync(_repo.Path, Branch);
        var commentWorker = new StubWorker("commenter", async (dir, ct) =>
        {
            var doc = Path.Combine(dir, "plan.md");
            var existing = await File.ReadAllTextAsync(doc, ct);
            await File.WriteAllTextAsync(doc, "\uFEFF<!-- Phase 2 Plan Reviewed -->\n" + existing, ct);
            return new WorkerResult(0, null, "reviewed", TimedOut: false, Cancelled: false, TimeSpan.Zero);
        });
        var noopEscalation = new StubWorker("claude", (_, _) =>
            Task.FromResult(new WorkerResult(0, null, "no changes", TimedOut: false, Cancelled: false, TimeSpan.Zero)));

        var engine = Engine(commentWorker, noopEscalation);
        var request = new RepairRequest(
            "job-trivial", "s1", RepairKind.SubtaskNoChanges, _repo.Path, Branch, "Implement the plan", "commenter", "",
            [], [], [], null);

        var outcome = await engine.RepairAsync(request, null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(before, await _worktrees.ResolveCommitAsync(_repo.Path, Branch));
        var events = await _store.ReadJobAsync("job-trivial");
        var finished = events.First(e => e.Type == JobEventTypes.RepairFinished).GetPayload<RepairFinished>();
        Assert.False(finished.Succeeded);
        Assert.Contains("trivial no-op diff", finished.Reason);
        await AssertNoWorktreesLeftAsync();
    }

    /// <summary>
    /// Commits a fake <c>dotnet</c> test runner to the branch. It logs each invocation ("fast" when the command carries
    /// the <c>--filter</c> of a narrowed run, "full" otherwise) and passes or fails the narrowed run as asked.
    /// </summary>
    private async Task<string> TestRunnerAsync(bool fastPasses)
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
                $"  *--filter*) echo fast >> \"$log\"; exit {fastExit} ;;\n" +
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
