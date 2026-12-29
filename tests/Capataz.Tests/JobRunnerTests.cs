using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Job runner flow with a real git repo and event store, a fake subtask runner and a scripted repair engine.</summary>
public sealed class JobRunnerTests : IAsyncLifetime
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private readonly TempDir _data = new("capataz-runner");
    private TempGitRepo _repo = null!;
    private DataPaths _paths = null!;
    private WorktreeManager _wt = null!;
    private IEventStore _store = null!;
    private readonly ScriptedRepairEngine _repair = new();
    private readonly SemaphoreSlim _git = new(1, 1);

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _paths = new DataPaths(_data.Path);
        var dbOptions = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(dbOptions);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        _store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        _wt = new WorktreeManager(_repo.Git, Build.Reaper());
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _repo.Dispose();
        _data.Dispose();
        return Task.CompletedTask;
    }

    private static Subtask S(string id) => new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], [], "done", "fake");

    private sealed class ScriptedRepairEngine : IRepairEngine
    {
        public List<RepairRequest> Requests { get; } = [];
        public Func<RepairRequest, CancellationToken, Task<RepairOutcome>> Handler { get; set; } =
            (_, _) => Task.FromResult(Failed());

        public Task<RepairOutcome> RepairAsync(RepairRequest request, ILogger? log, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request);
            return Handler(request, ct);
        }

        public static RepairOutcome Failed(params string[] output) =>
            new(false, null, 2, 1, output, null, 0m, 0m, "needs_human");

        public static RepairOutcome Succeeded(string commit) =>
            new(true, commit, 1, 0, [], null, 0m, 0m, null);
    }

    /// <summary>Creates each subtask's branch from the base commit with the files the test scripted for it.</summary>
    private sealed class FileWritingSubtaskRunner(JobRunnerTests owner, Dictionary<string, (string File, string Content)> files) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var (file, content) = files[request.Subtask.Id];
            await owner._git.WaitAsync(ct);
            try
            {
                var path = Path.Combine(owner._data.Path, "sub-" + request.Subtask.Id);
                await owner._wt.CreateBranchWorktreeAsync(request.RepoPath, path, request.Branch, request.BaseCommit, ct);
                await File.WriteAllTextAsync(Path.Combine(path, file), content, ct);
                var commit = await owner._wt.CommitAllAsync(path, "change " + file, ct);
                await owner._wt.RemoveWorktreeAsync(request.RepoPath, path, ct);
                return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, true, null, commit?.Commit);
            }
            finally
            {
                owner._git.Release();
            }
        }
    }

    private async Task<string> RepairOnBranchAsync(RepairRequest r, Func<string, Task> edit)
    {
        var path = Path.Combine(_data.Path, "repair-" + Guid.NewGuid().ToString("N")[..8]);
        await _wt.CreateWorktreeOnBranchAsync(r.RepoPath, path, r.Branch);
        try
        {
            var merging = r.Kind == RepairKind.IntegrationConflict;
            if (merging)
                await _wt.StartMergeAsync(path, r.MergeBranch!);
            await edit(path);
            return merging
                ? await _wt.CommitMergeAsync(path, "resolve")
                : (await _wt.CommitAllAsync(path, "fix"))!.Commit;
        }
        finally
        {
            await _wt.RemoveWorktreeAsync(r.RepoPath, path);
        }
    }

    private async Task<(string JobId, List<TaskEvent> Events)> RunJobAsync(
        string[] subtasks, Dictionary<string, (string File, string Content)> files, string? testCommand,
        CancellationToken ct = default, FakeLead? leadOverride = null, Func<JobCreated, JobCreated>? configureJob = null,
        CapatazOptions? capatazOptions = null, IJobEscalator? escalator = null, ILead? fallbackLead = null,
        IWorkerHealth? health = null, IUsageSource? claudeUsage = null, Func<string, ILead?>? resolveLead = null,
        Verifier? verifier = null, IReadOnlyList<string>? leadNames = null, TimeProvider? time = null, FailingLint? lint = null)
    {
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(_repo.Path, "Build the thing", testCommand, null, ["fake"], "HEAD", _repo.InitialCommit, false);
        if (configureJob is not null)
            job = configureJob(job);
        await _store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));

        var lead = leadOverride ?? new FakeLead().Enqueue(new Plan([.. subtasks.Select(S)]));
        var options = Options.Create(capatazOptions ?? new CapatazOptions());
        var scheduler = Build.JobScheduler(new FileWritingSubtaskRunner(this, files), _store, _repair, paths: _paths);
        var runner = Build.JobRunner(
            lead, scheduler, _store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(_wt, _paths, _store),
            new JobVerifier(verifier ?? new Verifier(_wt), _wt, _store, options, _paths),
            _repair, _wt, _paths,
            budget: claudeUsage is null ? null : Build.BudgetGuard(_store, options, TimeProvider.System, claudeUsage: claudeUsage),
            escalator: escalator, fallbackLead: fallbackLead, health: health, resolveLead: resolveLead,
            leadNames: leadNames, time: time,
            checks: lint is null ? null : Build.CheckPipeline(_store, _paths, _wt, options, source: lint, runner: lint),
            stageRunner: lint);

        await runner.RunAsync(jobId, job, ct, CancellationToken.None).WaitAsync(TestTimeout);
        return (jobId, [.. (await _store.ReadJobAsync(jobId)).Where(e => e.TaskId == jobId)]);
    }

    private async Task<string> GitAsync(params string[] args) => (await _repo.Git.RunCheckedAsync(_repo.Path, args)).Trim();

    private static T Payload<T>(IEnumerable<TaskEvent> events, string type) => events.Single(e => e.Type == type).GetPayload<T>();

    private static Dictionary<string, (string, string)> Files(params (string Id, string File, string Content)[] items) =>
        items.ToDictionary(i => i.Id, i => (i.File, i.Content));

    private const string FileExists = "git cat-file -e HEAD:{0}";

    private sealed class RecordingHealth : IWorkerHealth
    {
        public List<(string Worker, string Reason)> Failures { get; } = [];
        public List<string> Successes { get; } = [];
        public HashSet<string> Unavailable { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsAvailable(string worker, string? model = null) => !Unavailable.Contains(worker);
        public WorkerHealthStatus GetStatus(string worker, string? model = null) =>
            new(worker, IsAvailable(worker), 0, null, null);
        public bool TryAcquire(string worker, string? model = null) => IsAvailable(worker);
        public void RecordSuccess(string worker, string? model = null) => Successes.Add(worker);
        public void RecordFailure(string worker, string reason, string? model = null) => Failures.Add((worker, reason));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_lead_that_fails_with_a_429_hands_the_next_attempt_to_the_fallback_lead()
    {
        var health = new RecordingHealth();
        var lead = new FakeLead("primary").EnqueueError("Gemini API HTTP 429 (RESOURCE_EXHAUSTED): quota");
        var fallback = new FakeLead("reserve").Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, fallbackLead: fallback, health: health);

        Assert.Equal(1, lead.Calls);
        Assert.Equal(1, fallback.Calls);
        var failure = Assert.Single(health.Failures);
        Assert.Equal("primary", failure.Worker);
        Assert.Contains("429", failure.Reason);
        Assert.Equal(["reserve"], health.Successes);
        Assert.Contains(events, e => e.Type == JobEventTypes.JobCompleted);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Every_configured_lead_is_tried_before_a_provider_failure_ends_the_job()
    {
        var health = new RecordingHealth();
        var lead = new FakeLead("primary").EnqueueError("gemini timed out after 300s");
        var escalation = new FakeLead("escalation").EnqueueError("HTTP 503 service unavailable");
        var fallback = new FakeLead("reserve").Enqueue(new Plan([S("A")]));
        var options = new CapatazOptions();
        options.Lead.EscalationProvider = "escalation";

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, fallbackLead: fallback, health: health,
            capatazOptions: options, resolveLead: name => name == "escalation" ? escalation : null);

        Assert.Equal((1, 1, 1), (lead.Calls, escalation.Calls, fallback.Calls));
        Assert.Equal(["primary", "escalation"], health.Failures.Select(f => f.Worker));
        Assert.Contains(events, e => e.Type == JobEventTypes.JobCompleted);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task In_auto_mode_a_plan_that_gains_nothing_runs_in_sequence_and_says_why()
    {
        var options = new CapatazOptions();
        options.Swarm.Mode = "auto";

        var (_, events) = await RunJobAsync(
            ["A", "B"], Files(("A", "a.txt", "a\n"), ("B", "b.txt", "b\n")), null, capatazOptions: options);

        var decision = Payload<SwarmDecided>(events, JobEventTypes.SwarmDecided);
        Assert.Equal(("auto", false, SwarmReasons.FewSubtasks, 1), (decision.Mode, decision.Split, decision.Reason, decision.Workers));
        Assert.Equal(["A"], Payload<PlanCreated>(events, JobEventTypes.PlanCreated).Plan.Subtasks[1].DependsOn);
        Assert.Contains(events, e => e.Type == JobEventTypes.JobCompleted);
    }

    private sealed class ClaudeWeek(double used) : IUsageSource
    {
        public ClaudeUsageStatus? Peek() => new([new ClaudeUsageWindow("week", null, used, null, null)], DateTimeOffset.UtcNow);
    }

    [Theory]
    [InlineData(91, 0)]
    [InlineData(50, 1)]
    [Trait("Category", "Slow")]
    public async Task A_claude_reserve_lead_takes_over_only_with_quota_left(double used, int calls)
    {
        var lead = new FakeLead("gemini").EnqueueError("Gemini API HTTP 429 (RESOURCE_EXHAUSTED): quota").Enqueue(new Plan([S("A")]));
        var claude = new FakeLead("claude").Enqueue(new Plan([S("A")]));

        await RunJobAsync(["A"], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, fallbackLead: claude,
            health: new RecordingHealth(), claudeUsage: new ClaudeWeek(used));

        Assert.Equal(calls, claude.Calls);
    }

    [Fact]
    public async Task A_lead_with_an_open_circuit_is_replaced_by_the_fallback_lead()
    {
        var health = new RecordingHealth();
        health.Unavailable.Add("primary");
        var lead = new FakeLead("primary").Enqueue(new Plan([S("A")]));
        var fallback = new FakeLead("reserve").Enqueue(new Plan([S("A")]));

        await RunJobAsync(["A"], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, fallbackLead: fallback, health: health);

        Assert.Equal(0, lead.Calls);
        Assert.Equal(1, fallback.Calls);
    }

    /// <summary>A clock that jumps to the end of each wait instead of waiting.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Now { get; private set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Now += dueTime;
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_lead_out_of_quota_hands_over_to_another_registered_lead()
    {
        var clock = new JumpingClock();
        var lead = new FakeLead("primary")
            .EnqueueError("Lead failed (exit 1): You've hit your 5-hour limit \u00b7 resets 11:10pm (America/Sao_Paulo)");
        var third = new FakeLead("third").Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync([], Files(), null, leadOverride: lead, configureJob: j => j with { PlanOnly = true },
            health: Build.WorkerHealthTracker(time: clock), resolveLead: name => name == "third" ? third : name == "primary" ? lead : null,
            leadNames: ["primary", "third"], time: clock);

        Assert.Equal((1, 1), (lead.Calls, third.Calls));
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.PlanWaiting);
        Assert.Equal(JobEventTypes.JobCompleted, events[^1].Type);
    }

    [Fact]
    public async Task With_every_lead_out_of_quota_the_job_waits_for_the_first_one_back()
    {
        var clock = new JumpingClock();
        var lead = new FakeLead("primary").EnqueueError("Lead failed (exit 1): You've hit your weekly limit, resets in 3h");
        var fallback = new FakeLead("reserve")
            .EnqueueError("Lead failed (exit 1): You've hit your 5-hour limit, resets in 2h").Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync([], Files(), null, leadOverride: lead, fallbackLead: fallback,
            configureJob: j => j with { PlanOnly = true }, health: Build.WorkerHealthTracker(time: clock), time: clock);

        var waiting = Payload<PlanWaiting>(events, JobEventTypes.PlanWaiting);
        Assert.Equal("reserve", waiting.Lead);
        Assert.Equal(JumpingClock.Start.AddHours(2), waiting.Until);
        Assert.Contains("5-hour limit", waiting.Reason);
        Assert.Equal((1, 2), (lead.Calls, fallback.Calls));
        Assert.Equal(waiting.Until, clock.Now);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.PlanRejected);
        Assert.Equal(JobEventTypes.JobCompleted, events[^1].Type);
    }

    [Fact]
    public async Task A_wait_for_quota_past_the_ceiling_fails_the_job()
    {
        var clock = new JumpingClock();
        var options = new CapatazOptions();
        options.Admission.MaxWaitHours = 1;
        var lead = new FakeLead("primary").EnqueueError("Lead failed (exit 1): You've hit your 5-hour limit, resets in 2h");

        var (_, events) = await RunJobAsync([], Files(), null, leadOverride: lead, capatazOptions: options,
            health: Build.WorkerHealthTracker(time: clock), time: clock);

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.StartsWith("no lead with quota left: ", failed.Reason);
        Assert.Contains("5-hour limit", failed.Reason);
        Assert.Equal(FailureCategory.Quota, failed.Category);
        Assert.Equal(1, lead.Calls);
        Assert.Equal(JumpingClock.Start.AddHours(1), clock.Now);
        Assert.Single(events, e => e.Type == JobEventTypes.PlanWaiting);
    }

    [Fact]
    public async Task A_bad_plan_is_not_a_provider_failure()
    {
        var health = new RecordingHealth();
        var lead = new FakeLead("primary").EnqueueError("not json").Enqueue(new Plan([S("A")]));
        var fallback = new FakeLead("reserve");

        await RunJobAsync(["A"], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, fallbackLead: fallback, health: health);

        Assert.Empty(health.Failures);
        Assert.Equal(2, lead.Calls);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task A_lead_whose_plan_is_invalid_hands_over_to_the_next_lead()
    {
        var health = new RecordingHealth();
        var readOnly = new Subtask("read-plan", "Read the plan", "Read it", ["A.txt"], [], "plan read", "fake");
        var lead = new FakeLead("primary").Enqueue(new Plan([readOnly]));
        var fallback = new FakeLead("reserve").Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, fallbackLead: fallback, health: health);

        Assert.Equal(["primary", "reserve"], events.Where(e => e.Type == JobEventTypes.PlanRequested)
            .Select(e => e.GetPayload<PlanRequested>().Lead));
        Assert.Equal(2, Payload<PlanCreated>(events, JobEventTypes.PlanCreated).Attempt);
        Assert.False(string.IsNullOrEmpty(Assert.Single(fallback.Requests).PreviousError));
        Assert.Empty(health.Failures);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Merges_verifies_and_completes_with_the_integration_branch()
    {
        var (jobId, events) = await RunJobAsync(
            ["A", "B"], Files(("A", "a.txt", "a\n"), ("B", "b.txt", "b\n")), string.Format(FileExists, "b.txt"));

        var completed = Payload<JobCompleted>(events, JobEventTypes.JobCompleted);
        Assert.Equal(JobIntegrator.BranchName(jobId), completed.IntegrationBranch);
        Assert.Equal(await GitAsync("rev-parse", completed.IntegrationBranch!), completed.IntegrationCommit);
        Assert.Equal("a", await GitAsync("show", $"{completed.IntegrationBranch}:a.txt"));
        Assert.Equal("b", await GitAsync("show", $"{completed.IntegrationBranch}:b.txt"));
        Assert.Empty(_repair.Requests);

        var types = events.Select(e => e.Type).ToList();
        Assert.Contains(JobEventTypes.IntegrationStarted, types);
        Assert.Contains(JobEventTypes.IntegrationMerged, types);
        Assert.Contains(JobEventTypes.JobVerifyStarted, types);
        Assert.True(Payload<JobVerifyFinished>(events, JobEventTypes.JobVerifyFinished).Passed);
        Assert.Equal(JobEventTypes.JobCompleted, types[^1]);
        Assert.Equal("main", await GitAsync("rev-parse", "--abbrev-ref", "HEAD"));
    }

    [Fact]
    public async Task Without_a_test_command_the_job_completes_right_after_integrating()
    {
        var (_, events) = await RunJobAsync(["A"], Files(("A", "a.txt", "a\n")), null);

        Assert.NotNull(Payload<JobCompleted>(events, JobEventTypes.JobCompleted).IntegrationCommit);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobVerifyStarted);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repaired_conflict_continues_with_the_remaining_branches()
    {
        _repair.Handler = async (request, _) =>
        {
            var commit = await RepairOnBranchAsync(request, path => File.WriteAllTextAsync(Path.Combine(path, "same.txt"), "resolved\n"));
            return ScriptedRepairEngine.Succeeded(commit);
        };

        var (jobId, events) = await RunJobAsync(
            ["A", "B", "C"],
            Files(("A", "same.txt", "from a\n"), ("B", "same.txt", "from b\n"), ("C", "c.txt", "c\n")),
            string.Format(FileExists, "c.txt"));

        var request = Assert.Single(_repair.Requests);
        Assert.Equal(RepairKind.IntegrationConflict, request.Kind);
        Assert.Null(request.SubtaskId);
        Assert.Equal(JobIntegrator.BranchName(jobId), request.Branch);
        Assert.Equal(JobScheduler.BranchName(jobId, "B"), request.MergeBranch);
        Assert.Contains("same.txt", request.ConflictFiles);

        var completed = Payload<JobCompleted>(events, JobEventTypes.JobCompleted);
        Assert.Equal(await GitAsync("rev-parse", completed.IntegrationBranch!), completed.IntegrationCommit);
        Assert.Equal("resolved", await GitAsync("show", $"{completed.IntegrationBranch}:same.txt"));
        Assert.Equal("c", await GitAsync("show", $"{completed.IntegrationBranch}:c.txt"));
        Assert.Contains(events, e => e.Type == JobEventTypes.IntegrationConflict);
        Assert.Contains(events, e => e.Type == JobEventTypes.IntegrationMerged);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failing_test_is_repaired_and_reverified()
    {
        _repair.Handler = async (request, _) =>
        {
            var commit = await RepairOnBranchAsync(request, path => File.WriteAllTextAsync(Path.Combine(path, "fixed.txt"), "ok\n"));
            return ScriptedRepairEngine.Succeeded(commit);
        };

        var (jobId, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), string.Format(FileExists, "fixed.txt"));

        var request = Assert.Single(_repair.Requests);
        Assert.Equal(RepairKind.IntegrationTest, request.Kind);
        Assert.Equal(string.Format(FileExists, "fixed.txt"), request.VerifyCommand);
        Assert.Equal(JobIntegrator.BranchName(jobId), request.Branch);

        var finished = events.Where(e => e.Type == JobEventTypes.JobVerifyFinished).Select(e => e.GetPayload<JobVerifyFinished>()).ToList();
        Assert.Equal([false, true], finished.Select(f => f.Passed));
        // The repair engine already ran the tests on its commit: the second result is reused, not run again.
        Assert.Equal([false, true], finished.Select(f => f.Reused));

        var completed = Payload<JobCompleted>(events, JobEventTypes.JobCompleted);
        Assert.Equal(await GitAsync("rev-parse", JobIntegrator.BranchName(jobId)), completed.IntegrationCommit);
        Assert.Equal("ok", await GitAsync("show", $"{completed.IntegrationBranch}:fixed.txt"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_unrepairable_conflict_fails_as_needs_human_and_keeps_the_branches()
    {
        var (jobId, events) = await RunJobAsync(
            ["A", "B"], Files(("A", "same.txt", "from a\n"), ("B", "same.txt", "from b\n")), null);

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.Equal("needs_human", failed.Reason);
        Assert.Equal("needs_human", failed.FailureKind);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobCompleted);
        foreach (var id in new[] { "A", "B" })
            Assert.Equal(JobScheduler.BranchName(jobId, id), await GitAsync("for-each-ref", "--format=%(refname:short)", "refs/" + JobScheduler.BranchName(jobId, id)));
        Assert.Equal(JobIntegrator.BranchName(jobId), await GitAsync("for-each-ref", "--format=%(refname:short)", "refs/" + JobIntegrator.BranchName(jobId)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_unrepairable_test_failure_fails_as_needs_human_with_the_last_output()
    {
        _repair.Handler = (_, _) => Task.FromResult(ScriptedRepairEngine.Failed("boom", "still broken"));

        var (jobId, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), string.Format(FileExists, "never.txt"));

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.Equal("needs_human", failed.Reason);
        Assert.Equal("needs_human", failed.FailureKind);
        Assert.Equal(["boom", "still broken"], failed.LastTestOutput);
        Assert.Equal("integration tests failed and could not be repaired", failed.Detail);
        Assert.Equal(["A"], failed.CompletedSubtasks);
        Assert.Equal(JobIntegrator.BranchName(jobId), await GitAsync("for-each-ref", "--format=%(refname:short)", "refs/" + JobIntegrator.BranchName(jobId)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_repair_refused_by_budget_or_policy_says_why_in_the_detail()
    {
        _repair.Handler = (_, _) => Task.FromResult(ScriptedRepairEngine.Failed("boom") with { LastReason = "budget exhausted" });

        var (_, events) = await RunJobAsync(["A"], Files(("A", "a.txt", "a\n")), string.Format(FileExists, "never.txt"));

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.Equal("needs_human", failed.Reason);
        Assert.Contains("budget exhausted", failed.Detail);
    }

    /// <summary>One integration stage that always fails.</summary>
    private sealed class FailingLint : IStageSource, IStageRunner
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_check_repair_that_stops_says_why_in_the_detail()
    {
        _repair.Handler = (_, _) => Task.FromResult(ScriptedRepairEngine.Failed("boom") with { LastReason = "budget exhausted" });
        var options = new CapatazOptions { ValidateCommands = false };
        // The programs a motion job needs are not expected on the machine of the tests.
        (options.Media.FfprobePath, options.Media.FfmpegPath) = ("git", "git");

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), null, configureJob: j => j with { Kind = "motion" },
            capatazOptions: options, lint: new FailingLint());

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.Contains("budget exhausted", failed.Detail);
    }

    [Fact]
    public async Task A_failed_subtask_ends_the_job_with_its_reason_in_the_detail()
    {
        // No file scripted for "A": its run throws.
        var (_, events) = await RunJobAsync(["A"], Files(), null);

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.StartsWith("subtask A failed: ", failed.Reason);
        Assert.False(string.IsNullOrWhiteSpace(failed.Detail));
        Assert.Contains(failed.Detail!, failed.Reason);
    }

    /// <summary>A base commit with a lockfile, so the verification plans a dependency install before the command.</summary>
    private async Task<string> CommitLockfileAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "package-lock.json"), "{}");
        await GitAsync("add", "-A");
        await GitAsync("-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "lockfile");
        return await GitAsync("rev-parse", "HEAD");
    }

    // job-radar-au at bd6bbf3: `dotnet restore` fails with NU1903 at the base itself; the job used to spend three repairs.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_install_that_fails_at_the_base_too_ends_the_job_with_that_reason_and_no_repair()
    {
        var baseCommit = await CommitLockfileAsync();
        var verifier = new Verifier(_wt) { InstallRules = [("package-lock.json", "echo error NU1903 && exit 3")] };

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), "echo npm ok", verifier: verifier,
            configureJob: j => j with { BaseCommit = baseCommit });

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.Equal(JobRunner.BaseInstallFailed, failed.Reason);
        Assert.Equal("needs_human", failed.FailureKind);
        Assert.Contains(failed.LastTestOutput!, l => l.Contains("NU1903", StringComparison.Ordinal));
        Assert.Equal(["A"], failed.CompletedSubtasks);
        Assert.Empty(_repair.Requests);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_install_the_diff_broke_still_goes_to_repair()
    {
        var baseCommit = await CommitLockfileAsync();
        var install = OperatingSystem.IsWindows() ? "if exist broken.txt (exit 3) else (exit 0)" : "test ! -f broken.txt";
        var verifier = new Verifier(_wt) { InstallRules = [("package-lock.json", install)] };

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "broken.txt", "x\n")), "echo npm ok", verifier: verifier,
            configureJob: j => j with { BaseCommit = baseCommit });

        Assert.Equal("needs_human", Payload<JobFailed>(events, JobEventTypes.JobFailed).Reason);
        Assert.Equal(RepairKind.IntegrationTest, Assert.Single(_repair.Requests).Kind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_test_that_fails_at_the_base_too_ends_the_job_with_that_reason_and_no_repair()
    {
        const string command = "echo dotnet test && echo   Failed Sample.OldTests.Stays_red [1 ms] && echo Test summary: total: 1, failed: 1 && exit 1";

        var (_, events) = await RunJobAsync(["A"], Files(("A", "a.dat", "a\n")), command);

        var failed = Payload<JobFailed>(events, JobEventTypes.JobFailed);
        Assert.Equal(JobRunner.BaseTestsFail, failed.Reason);
        Assert.Equal("needs_human", failed.FailureKind);
        Assert.Contains(failed.LastTestOutput!, l => l.Contains("Sample.OldTests.Stays_red", StringComparison.Ordinal));
        Assert.Equal(["A"], failed.CompletedSubtasks);
        Assert.Empty(_repair.Requests);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_test_that_only_fails_with_the_change_still_goes_to_repair()
    {
        var command = "echo dotnet test && " + (OperatingSystem.IsWindows()
            ? "if exist broken.dat (echo   Failed Sample.OldTests.Stays_red [1 ms] && echo Test summary: total: 1, failed: 1 && exit 1) else (exit 0)"
            : "if test -f broken.dat; then echo '  Failed Sample.OldTests.Stays_red [1 ms]'; echo Test summary: total: 1, failed: 1; exit 1; fi");

        var (_, events) = await RunJobAsync(["A"], Files(("A", "broken.dat", "x\n")), command);

        Assert.Equal("needs_human", Payload<JobFailed>(events, JobEventTypes.JobFailed).Reason);
        Assert.Equal(RepairKind.IntegrationTest, Assert.Single(_repair.Requests).Kind);
    }

    private sealed class RecordingEscalator(string? newJobId = "next-job") : IJobEscalator
    {
        public List<(string JobId, JobCreated Job, string Reason, IReadOnlyList<string> Output)> Calls { get; } = [];

        public Task<string?> EscalateAsync(string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add((jobId, job, reason, lastOutput));
            return Task.FromResult(newJobId);
        }
    }

    private static JobCreated AsSkipPlan(JobCreated job, bool escalateOnFailure) =>
        job with { SkipPlan = true, EscalateOnFailure = escalateOnFailure };

    [Fact]
    public async Task The_first_plan_uses_the_lead_model_and_the_retry_the_escalation_model()
    {
        var lead = new FakeLead().EnqueueError("not json").Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync(
            [], Files(("A", "a.txt", "a\n")), null, leadOverride: lead,
            configureJob: j => j with { PriorFailure = "the earlier run failed" });

        Assert.Equal(2, lead.Calls);
        var requests = lead.Requests;
        Assert.Equal("sonnet", requests[0].Model);
        Assert.Equal("opus", requests[1].Model);
        Assert.Equal("not json", requests[1].PreviousError);
        Assert.All(requests, r => Assert.Equal("the earlier run failed", r.PriorFailure));
        Assert.Contains("README.md", requests[0].RepoMap);
        Assert.Equal(JobEventTypes.JobCompleted, events[^1].Type);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_no_plan_job_that_needs_a_human_is_escalated_before_job_failed()
    {
        _repair.Handler = (_, _) => Task.FromResult(ScriptedRepairEngine.Failed("boom", "still broken"));
        var escalator = new RecordingEscalator();

        var (jobId, events) = await RunJobAsync(
            [], Files(("main", "a.txt", "a\n")), string.Format(FileExists, "never.txt"),
            leadOverride: new FakeLead(), configureJob: j => AsSkipPlan(j, true), escalator: escalator);

        var call = Assert.Single(escalator.Calls);
        Assert.Equal(jobId, call.JobId);
        Assert.True(call.Job.SkipPlan);
        Assert.Contains("integration tests failed", call.Reason);
        Assert.Equal(["boom", "still broken"], call.Output);

        var types = events.Select(e => e.Type).ToList();
        Assert.True(types.IndexOf(JobEventTypes.JobEscalated) is > 0 && types.IndexOf(JobEventTypes.JobEscalated) < types.IndexOf(JobEventTypes.JobFailed));
        Assert.Equal(JobEventTypes.JobFailed, types[^1]);
        Assert.Equal("next-job", Payload<JobEscalated>(events, JobEventTypes.JobEscalated).NewJobId);
        Assert.Equal("needs_human", Payload<JobFailed>(events, JobEventTypes.JobFailed).FailureKind);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Cancelling_during_a_repair_ends_the_job_as_cancelled()
    {
        using var cts = new CancellationTokenSource();
        _repair.Handler = async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return ScriptedRepairEngine.Failed();
        };

        var (_, events) = await RunJobAsync(
            ["A"], Files(("A", "a.txt", "a\n")), string.Format(FileExists, "never.txt"), cts.Token);

        var cancelled = Payload<JobCancelled>(events, JobEventTypes.JobCancelled);
        Assert.Equal(JobRunner.CancelledReason, cancelled.Reason);
        Assert.DoesNotContain(events, e => e.Type is JobEventTypes.JobCompleted or JobEventTypes.JobFailed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Running_out_of_turns_replans_once_without_exploring_on_the_escalation_model()
    {
        var lead = new FakeLead().EnqueueMaxTurns().Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: lead);

        Assert.Equal(2, lead.Calls);
        var retry = lead.Requests[1];
        Assert.True(retry.OutOfTurns);
        Assert.Null(retry.PreviousError);
        Assert.Equal("opus", retry.Model);
        Assert.False(lead.Requests[0].OutOfTurns);
        var replan = Payload<PlanReplan>(events, JobEventTypes.PlanReplan);
        Assert.Equal(1, replan.Attempt);
        Assert.Contains("max turns", replan.Reason);
        Assert.Equal(2, Payload<PlanCreated>(events, JobEventTypes.PlanCreated).Attempts.Count);
        Assert.Equal(JobEventTypes.JobCompleted, events[^1].Type);
    }

    [Fact]
    public async Task The_replan_happens_only_once_per_job()
    {
        var lead = new FakeLead().EnqueueMaxTurns().EnqueueMaxTurns().Enqueue(new Plan([S("A")]));

        var (_, events) = await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: lead);

        Assert.Equal(2, lead.Calls);
        Assert.Single(events, e => e.Type == JobEventTypes.PlanReplan);
        Assert.Contains("max turns", Payload<PlanRejected>(events, JobEventTypes.PlanRejected).Reason);
        Assert.Equal(JobEventTypes.JobFailed, events[^1].Type);
    }

    [Fact]
    public async Task Without_ReplanOnMaxTurns_running_out_of_turns_is_an_ordinary_retry()
    {
        var lead = new FakeLead().EnqueueMaxTurns().Enqueue(new Plan([S("A")]));
        var capataz = new CapatazOptions { Lead = new LeadOptions { ReplanOnMaxTurns = false } };

        var (_, events) = await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: lead, capatazOptions: capataz);

        Assert.Equal(2, lead.Calls);
        Assert.False(lead.Requests[1].OutOfTurns);
        Assert.Contains("max turns", lead.Requests[1].PreviousError);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.PlanReplan);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task An_identical_request_on_the_same_commit_reuses_the_plan_without_calling_the_lead()
    {
        var first = new FakeLead().Enqueue(new Plan([S("A")], "the summary"));
        var (firstId, firstEvents) = await RunJobAsync(
            [], Files(("A", "a.txt", "a\n")), null, leadOverride: first, configureJob: j => j with { PlanOnly = true });
        Assert.NotNull(Payload<PlanCreated>(firstEvents, JobEventTypes.PlanCreated).CacheKey);

        var second = new FakeLead();
        var (_, events) = await RunJobAsync(
            [], Files(("A", "a.txt", "a\n")), null, leadOverride: second,
            configureJob: j => j with { PlanOnly = true, Prompt = "  Build   the thing \r\n" });

        Assert.Equal(0, second.Calls);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.PlanRequested);
        var created = Payload<PlanCreated>(events, JobEventTypes.PlanCreated);
        Assert.Equal(firstId, created.ReusedFrom);
        Assert.Empty(created.Attempts);
        Assert.Equal("the summary", created.Plan.Summary);
        Assert.Equal("A", Assert.Single(created.Plan.Subtasks).Id);
        Assert.Equal(JobEventTypes.JobCompleted, events[^1].Type);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_different_request_or_workers_or_disabled_reuse_calls_the_lead()
    {
        await RunJobAsync(
            [], Files(("A", "a.txt", "a\n")), null, leadOverride: new FakeLead().Enqueue(new Plan([S("A")])),
            configureJob: j => j with { PlanOnly = true });

        var other = new FakeLead().Enqueue(new Plan([S("A")]));
        await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: other,
            configureJob: j => j with { PlanOnly = true, Prompt = "Build another thing" });
        Assert.Equal(1, other.Calls);

        var workers = new FakeLead().Enqueue(new Plan([S("A")]));
        await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: workers,
            configureJob: j => j with { PlanOnly = true, AllowedWorkers = ["fake", "dsh"] });
        Assert.Equal(1, workers.Calls);

        var off = new FakeLead().Enqueue(new Plan([S("A")]));
        var (_, events) = await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: off,
            configureJob: j => j with { PlanOnly = true },
            capatazOptions: new CapatazOptions { Lead = new LeadOptions { ReusePlans = false } });
        Assert.Equal(1, off.Calls);

        var paired = new FakeLead().Enqueue(new Plan([S("A")]));
        await RunJobAsync([], Files(("A", "a.txt", "a\n")), null, leadOverride: paired,
            configureJob: j => j with { PlanOnly = true, Paired = new("set", "t1", "arm") });
        Assert.Equal(1, paired.Calls);
        Assert.Null(Payload<PlanCreated>(events, JobEventTypes.PlanCreated).ReusedFrom);
    }
}
