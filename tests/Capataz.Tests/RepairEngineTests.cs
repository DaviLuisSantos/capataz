using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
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
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);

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

    private RepairEngine Engine(IWorker rung1, IWorker claude, Action<RepairOptions>? configure = null)
    {
        var capataz = new CapatazOptions();
        configure?.Invoke(capataz.Repair);
        return new RepairEngine(
            new WorkerRegistry([rung1]),
            claude,
            _worktrees,
            new Verifier(_worktrees),
            _store,
            _paths,
            Options.Create(capataz));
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
}
