using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class JobSchedulerTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static Subtask S(string id, string worker = "fake", params string[] dependsOn) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], dependsOn, "done", worker);

    private static Plan P(params Subtask[] subtasks) => new(subtasks);

    /// <summary>Changes nothing and gives no answer, which is still a failure.</summary>
    private static FakeWorkerOptions Silent => new() { Name = "fake-silent", MakeChanges = false, FinalMessage = "" };

    private static TaskEvent Single(IEnumerable<TaskEvent> events, string type) => events.Single(e => e.Type == type);

    private static JobScheduler SchedulerWith(CoreHarness h, CapatazOptions options, WaveVerifier? waveVerifier = null) =>
        Build.JobScheduler(new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub), h.Store, h.Repair, h.Guard, h.Policy,
            worktrees: h.Worktrees, options: Microsoft.Extensions.Options.Options.Create(options), waveVerifier: waveVerifier, paths: h.Paths);

    private static CapatazOptions LegacyOptions() => new() { VerifyOnlyAtEnd = false };

    private static WaveVerifier WaveVerifierFor(CoreHarness h, CapatazOptions options)
    {
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        return new WaveVerifier(new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, wrapped, h.Paths), h.Worktrees, h.Paths);
    }

    private sealed class BarrierWorker(string name, string fileName, Func<CancellationToken, Task> onStarted) : IWorker
    {
        private readonly FakeWorker _inner = new(new FakeWorkerOptions { Name = name, FileName = fileName });

        public string Name => _inner.Name;

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit,
            Func<OutputLine, ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            await onStarted(cancellationToken).ConfigureAwait(false);
            return await _inner.RunAsync(workingDirectory, prompt, timeLimit, onProgress, cancellationToken, settings).ConfigureAwait(false);
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Dependencies_run_in_order_and_independent_subtasks_overlap()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var arrived = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WaitForPeerAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrived) == 2)
                bothStarted.TrySetResult();
            await bothStarted.Task.WaitAsync(TestTimeout, ct);
        }

        await using var h = await CoreHarness.CreateAsync(2,
            [new BarrierWorker("fake-delay-a", "a.txt", WaitForPeerAsync), new BarrierWorker("fake-delay-b", "b.txt", WaitForPeerAsync)],
            new FakeWorkerOptions { Name = "fake-delay-c", FileName = "c.txt" });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-delay-a"), S("B", "fake-delay-b"), S("C", "fake-delay-c", "A", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(result.Succeeded, result.FailureReason);
        Assert.True(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Equal(["A", "B", "C"], result.Completed);
        Assert.Equal([.. new[] { "A", "B", "C" }.Select(id => JobScheduler.BranchName(jobId, id))], result.Branches);

        var a = await h.SubtaskEventsAsync(jobId, "A");
        var b = await h.SubtaskEventsAsync(jobId, "B");
        var c = await h.SubtaskEventsAsync(jobId, "C");
        var cStarted = Single(c, EventTypes.WorkerStarted);
        foreach (var dep in new[] { a, b })
        {
            var finished = Single(dep, EventTypes.WorkerFinished);
            Assert.True(finished.Id < cStarted.Id);
            Assert.True(finished.OccurredAt <= cStarted.OccurredAt);
        }
        // A and B ran at the same time (MaxConcurrency = 2).
        Assert.True(Single(a, EventTypes.WorkerStarted).Id < Single(b, EventTypes.WorkerFinished).Id);
        Assert.True(Single(b, EventTypes.WorkerStarted).Id < Single(a, EventTypes.WorkerFinished).Id);

        var scheduled = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>()).ToDictionary(s => s.SubtaskId);
        Assert.Equal([JobScheduler.BranchName(jobId, "A"), JobScheduler.BranchName(jobId, "B")], scheduled["C"].MergeBranches);
        Assert.Empty(scheduled["A"].MergeBranches);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Resumed_job_does_not_run_kept_subtasks_again_and_dependents_see_their_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" },
            new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" });
        var (jobId, job) = await h.CreateJobAsync(repo);

        // Before the interruption only A got done.
        var first = await h.Scheduler.RunAsync(jobId, P(S("A", "fake-a")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(["A"], first.Completed);
        var scheduledBefore = (await h.JobStreamEventsAsync(jobId)).Count(e => e.Type == JobEventTypes.SubtaskScheduled);

        var plan = P(S("A", "fake-a"), S("B", "fake-b", "A"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None, ["A"]).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(["A", "B"], result.Completed);
        var scheduled = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskScheduled)
            .Select(e => e.GetPayload<SubtaskScheduled>()).ToList();
        Assert.Equal(scheduledBefore + 1, scheduled.Count); // only B was scheduled again
        Assert.Equal([JobScheduler.BranchName(jobId, "A")], scheduled.Last().MergeBranches);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Concurrency_is_limited_by_the_queue_not_the_scheduler()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-delay", FileName = "d.txt", Delay = TimeSpan.FromMilliseconds(600) });
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-delay"), S("B", "fake-delay"), S("C", "fake-delay"), S("D", "fake-delay"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(result.Succeeded);

        var running = 0;
        var max = 0;
        foreach (var e in (await h.Store.ReadJobAsync(jobId)).Where(e => e.Type is EventTypes.WorkerStarted or EventTypes.WorkerFinished))
        {
            running += e.Type == EventTypes.WorkerStarted ? 1 : -1;
            max = Math.Max(max, running);
        }
        Assert.Equal(2, max);
    }

    [Fact]
    public async Task Failure_skips_transitive_dependents_and_fails_the_result()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Silent);
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-silent"), S("B", "fake", "A"), S("C", "fake", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Empty(result.Completed);
        Assert.Contains("subtask A failed", result.FailureReason);
        Assert.Contains("needs_human", result.FailureReason);
        var call = Assert.Single(h.Repair.Calls);
        Assert.Equal((RepairKind.SubtaskNoChanges, "A"), (call.Kind, call.SubtaskId));
        Assert.Equal(JobScheduler.BranchName(jobId, "A"), call.Branch);

        var skipped = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskSkipped)
            .Select(e => e.GetPayload<SubtaskSkipped>()).ToDictionary(s => s.SubtaskId);
        Assert.Equal(["B", "C"], skipped.Keys.Order());
        Assert.All(skipped.Values, s => Assert.Equal("dependency A failed", s.Reason));
        // Skipped subtasks never became tasks.
        Assert.Empty(await h.SubtaskEventsAsync(jobId, "B"));
    }

    [Fact]
    public async Task A_failure_does_not_stop_the_subtasks_that_do_not_depend_on_it()
    {
        using var repo = await TempGitRepo.CreateAsync();
        CoreHarness? harness = null;
        string? job = null;
        // C is over only after the failure of A was dealt with: D would then start in a job that already has a failure.
        async Task AfterTheFailureAsync(CancellationToken ct) => Assert.True(await harness!.WaitUntilAsync(async () =>
            (await harness.JobStreamEventsAsync(job!)).Any(e => e.Type == JobEventTypes.SubtaskSkipped)));
        await using var h = harness = await CoreHarness.CreateAsync(2,
            [new BarrierWorker("fake-delay-c", "c.txt", AfterTheFailureAsync)], Silent);
        (job, var created) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-silent"), S("B", "fake", "A"), S("C", "fake-delay-c"), S("D", "fake", "C"));
        var result = await h.Scheduler.RunAsync(job, plan, created, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal("subtask A failed: needs_human", result.FailureReason);
        Assert.Equal(["C", "D"], result.Completed);
        Assert.Equal(["A", "B"], result.Missing);
    }

    [Fact]
    public async Task No_more_subtasks_than_the_limit_run_at_the_same_time()
    {
        var (now, most, gate) = (0, 0, new Lock());
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new CountingRunner(async () =>
        {
            lock (gate)
            {
                most = Math.Max(most, ++now);
                if (now == 2) two.TrySetResult();
            }
            await two.Task;
            lock (gate) now--;
        });
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(4);
        var (job, created) = await h.CreateJobAsync(repo);

        var result = await Build.JobScheduler(runner, h.Store, h.Repair, paths: h.Paths)
            .RunAsync(job, P(S("A"), S("B"), S("C"), S("D")), created, 60, CancellationToken.None, maxParallel: 2).WaitAsync(TestTimeout);

        Assert.Equal(["A", "B", "C", "D"], result.Completed.Order());
        Assert.Equal(2, most);
    }

    private sealed class CountingRunner(Func<Task> run) : ISubtaskRunner
    {
        public async Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            await run();
            return new SubtaskOutcome(request.Subtask.Id, "task-" + request.Subtask.Id, true, null, null);
        }
    }

    [Fact]
    public async Task Repair_request_carries_the_jobs_allowed_workers_and_budget_context()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Silent);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake", "fake-silent"] });

        await h.Scheduler.RunAsync(jobId, P(S("A", "fake-silent")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        var call = Assert.Single(h.Repair.Calls);
        Assert.Equal(["fake", "fake-silent"], call.AllowedWorkers);
        Assert.Equal((bool?)job.ForceClaude, call.ForceClaude);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Step_limit_keeps_partial_work_and_triggers_max_steps_repair()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, new FakeWorkerOptions { Name = "fake-steps", FileName = "A.txt", StepLimitHit = true });
        var (jobId, job) = await h.CreateJobAsync(repo, "exit 1");

        var result = await SchedulerWith(h, LegacyOptions()).RunAsync(jobId, P(S("A", "fake-steps")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        var call = Assert.Single(h.Repair.Calls);
        Assert.Equal((RepairKind.SubtaskMaxSteps, "A"), (call.Kind, call.SubtaskId));

        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.True(Single(events, EventTypes.WorkerFinished).GetPayload<WorkerFinished>().StepLimitHit);
        var committed = Single(events, EventTypes.ChangesCommitted).GetPayload<ChangesCommitted>();
        Assert.Contains("A.txt", committed.Files);
        Assert.StartsWith("max_steps: ", Single(events, EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Merge_conflict_fails_the_dependent_subtask()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);

        // "fake" writes FAKE_WORKER.txt with the prompt as content; the prompts differ, so the branches conflict.
        var plan = P(S("A"), S("B"), S("C", "fake", "A", "B"));
        var result = await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(["A", "B"], result.Completed.Order());
        Assert.Contains("subtask C failed", result.FailureReason);
        Assert.Contains("merge conflict with capataz/job-", result.FailureReason);
        Assert.Contains("FAKE_WORKER.txt", result.FailureReason);

        var c = await h.SubtaskEventsAsync(jobId, "C");
        Assert.Contains("merge conflict", Single(c, EventTypes.TaskFailed).GetPayload<TaskFailed>().Reason);
        Assert.DoesNotContain(c, e => e.Type == EventTypes.WorkerStarted);
        Assert.False(Directory.Exists(h.Paths.TaskWorktree(c[0].TaskId)));
    }

    [Fact]
    public async Task Cancellation_cancels_running_subtasks_and_skips_pending_ones()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo);

        var plan = P(S("A", "fake-slow"), S("B", "fake", "A"), S("C", "fake-slow"));
        using var cts = new CancellationTokenSource();
        var run = h.Scheduler.RunAsync(jobId, plan, job, 600, cts.Token);

        Assert.True(await h.WaitUntilAsync(async () =>
            (await h.Store.ReadJobAsync(jobId)).Count(e => e.Type == EventTypes.WorkerStarted) == 2));
        await cts.CancelAsync();
        var result = await run.WaitAsync(TestTimeout);

        Assert.True(result.Cancelled);
        Assert.False(result.Succeeded);
        Assert.Empty(result.Completed);

        foreach (var id in new[] { "A", "C" })
        {
            var events = await h.SubtaskEventsAsync(jobId, id);
            Assert.Equal(EventTypes.TaskCancelled, events[^1].Type);
            Assert.False(Directory.Exists(h.Paths.TaskWorktree(events[0].TaskId)));
        }
        var skipped = (await h.JobStreamEventsAsync(jobId)).Where(e => e.Type == JobEventTypes.SubtaskSkipped)
            .Select(e => e.GetPayload<SubtaskSkipped>()).ToList();
        var b = Assert.Single(skipped);
        Assert.Equal(("B", "job cancelled"), (b.SubtaskId, b.Reason));
        Assert.Empty(await h.SubtaskEventsAsync(jobId, "B"));
    }

    [Fact]
    public async Task Subtask_without_build_command_is_approved_without_verification()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: null);

        var result = await h.Scheduler.RunAsync(jobId, P(S("A")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.DoesNotContain(events, e => e.Type is EventTypes.VerifyStarted or EventTypes.VerifyFinished);
        var completed = Single(events, EventTypes.TaskCompleted).GetPayload<TaskCompleted>();
        Assert.True(completed.Approved);
        Assert.False(completed.Verified);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Failing_build_command_fails_the_subtask()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();

        var legacy = SchedulerWith(h, LegacyOptions());
        var (okJob, okCreated) = await h.CreateJobAsync(repo, buildCommand: "exit 0");
        var ok = await legacy.RunAsync(okJob, P(S("A")), okCreated, 60, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(ok.Succeeded, ok.FailureReason);
        Assert.True(Single(await h.SubtaskEventsAsync(okJob, "A"), EventTypes.TaskCompleted).GetPayload<TaskCompleted>().Verified);

        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");
        var result = await legacy.RunAsync(jobId, P(S("A"), S("B", "fake", "A")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.True(result.FailureReason!.Contains("subtask A failed: needs_human"), result.FailureReason);
        var request = Assert.Single(h.Repair.Calls);
        Assert.Equal(RepairKind.SubtaskBuild, request.Kind);
        Assert.Equal("exit 1", request.VerifyCommand);
        Assert.Equal("fake", request.RepairedWorkerName);
        var events = await h.SubtaskEventsAsync(jobId, "A");
        Assert.False(Single(events, EventTypes.TaskCompleted).GetPayload<TaskCompleted>().Approved);
        var skipped = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.SubtaskSkipped).GetPayload<SubtaskSkipped>();
        Assert.Equal("B", skipped.SubtaskId);
    }

    [Fact]
    public async Task Unrepaired_subtask_fails_the_job_with_needs_human_and_skips_dependents()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Silent);
        var (jobId, job) = await h.CreateJobAsync(repo);

        var result = await h.Scheduler.RunAsync(jobId, P(S("A", "fake-silent"), S("B", "fake", "A")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Empty(result.Completed);
        Assert.Equal("subtask A failed: needs_human", result.FailureReason);
        // The job carries the kind, so that it can be resumed.
        Assert.Equal(JobScheduler.NeedsHuman, result.FailureKind);
        Assert.Single(h.Repair.Calls);
        var skipped = (await h.JobStreamEventsAsync(jobId)).Single(e => e.Type == JobEventTypes.SubtaskSkipped).GetPayload<SubtaskSkipped>();
        Assert.Equal(("B", "dependency A failed"), (skipped.SubtaskId, skipped.Reason));
    }

    [Fact]
    public async Task An_exhausted_repair_keeps_the_workers_reason_in_the_failure_detail()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Silent);
        h.Repair.Handler = _ => FakeRepairEngine.Failure() with { LastReason = "verification failed (exit 1)", LastOutput = ["boom"] };
        var (jobId, job) = await h.CreateJobAsync(repo);

        var result = await h.Scheduler.RunAsync(jobId, P(S("A", "fake-silent")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal("subtask A failed: needs_human", result.FailureReason);
        Assert.Contains("without changing any file", result.FailureDetail);
        Assert.EndsWith("repair: verification failed (exit 1)\nboom", result.FailureDetail);
    }

    [Fact]
    public async Task Worker_that_cannot_run_is_not_repaired()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        h.Repair.Handler = request => FakeRepairEngine.Success("unexpected");
        var (jobId, job) = await h.CreateJobAsync(repo);

        var result = await h.Scheduler.RunAsync(jobId, P(S("A", "no-such-worker")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Contains("Unknown worker", result.FailureReason);
        Assert.Empty(h.Repair.Calls);
    }

    [Fact]
    public async Task Auto_routed_question_fails_over_to_next_healthy_worker_when_dsh_fails_with_quota_error()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var clock = TimeProvider.System;
        var data = new TempDir("capataz-failover");
        try
        {
            var dshRunner = new FailOnceSubtaskRunner(new()
            {
                ["dsh"] = _ => new SubtaskOutcome("main", "t1", false, "Worker exited with code 1: QUOTA (402): Insufficient Balance", null),
                ["codex"] = _ => new SubtaskOutcome("main", "t2", true, null, null),
            });
            var registry = new WorkerRegistry([
                new FakeWorker(new FakeWorkerOptions { Name = "dsh" }),
                new FakeWorker(new FakeWorkerOptions { Name = "codex" }),
            ]);
            await using var h = await CoreHarness.CreateAsync();
            var health = Build.WorkerHealthTracker(Microsoft.Extensions.Options.Options.Create(h.Options), clock);
            var catalog = Build.WorkerCatalog(registry, Microsoft.Extensions.Options.Options.Create(h.Options), health: health);
            var scheduler = Build.JobScheduler(dshRunner, h.Store, h.Repair, h.Guard, h.Policy, catalog, paths: h.Paths);

            var decision = new RouteDecision(true, "dsh", null, null, false, "cheapest", "haiku", AutoWorkers: true);
            var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Quais as pendencias?", configure: j => j with
            {
                Question = true,
                SkipPlan = true,
                AllowedWorkers = ["dsh"],
                Decision = decision,
            });

            var plan = P(S("main", "dsh"));
            await h.Store.AppendAsync(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), new EventScope(jobId, null));
            var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

            Assert.True(result.Succeeded, result.FailureReason);
            Assert.Equal(["dsh", "codex"], dshRunner.Calls);
            Assert.Equal(RouteReasons.WorkerFallback, dshRunner.LastRequest!.Route!.Reason);
            Assert.Equal("codex", dshRunner.LastRequest!.Route!.Worker);

            // Simulate the durable events recorded during failover scheduling and verify projection + affinity.
            var scopeMain = new EventScope(jobId, "main");
            await h.Store.AppendAsync(jobId, JobEventTypes.SubtaskScheduled,
                new SubtaskScheduled("main", "t1", "dsh", "", [], new RouteResolution("subtask", "dsh", null, null, "dsh", null, null, RouteReasons.Plan)),
                new EventScope(jobId, null));
            await h.Store.AppendAsync("t1", EventTypes.TaskFailed, new TaskFailed("Worker exited with code 1: QUOTA (402): Insufficient Balance"), scopeMain);
            await h.Store.AppendAsync(jobId, JobEventTypes.SubtaskScheduled,
                new SubtaskScheduled("main", "t2", "codex", "", [], dshRunner.LastRequest!.Route),
                new EventScope(jobId, null));
            await h.Store.AppendAsync("t2", EventTypes.TaskCompleted, new TaskCompleted(true, false), scopeMain);

            var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
            var subtask = Assert.Single(state.Subtasks);
            Assert.Equal("codex", subtask.Worker);
            Assert.Equal(SubtaskStatus.Succeeded, subtask.Status);
            Assert.Null(subtask.Reason);
            Assert.Equal("codex", JobService.PreviousWorkerOf(state));
        }
        finally
        {
            data.Dispose();
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("swarm", false)] // another worker would do the work in the name of the arm
    [InlineData("golden", true)] // the golden set measures the configuration as it is
    public async Task Explicit_allowed_workers_open_to_the_catalog_when_the_provider_refuses(string? arm, bool opens)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = new FailOnceSubtaskRunner(new()
        {
            ["dsh"] = _ => new SubtaskOutcome("main", "t1", false, "Worker exited with code 1: QUOTA (402): Insufficient Balance", null),
            ["codex"] = _ => new SubtaskOutcome("main", "t2", true, null, null),
        });
        var registry = new WorkerRegistry([
            new FakeWorker(new FakeWorkerOptions { Name = "dsh" }),
            new FakeWorker(new FakeWorkerOptions { Name = "codex" }),
        ]);
        var catalog = Build.WorkerCatalog(registry, Microsoft.Extensions.Options.Options.Create(h.Options));
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, catalog, paths: h.Paths);

        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Quais as pendencias?", configure: j => j with
        {
            Question = true,
            SkipPlan = true,
            AllowedWorkers = ["dsh"],
            Decision = null,
            Paired = arm is null ? null : new("set", "t1", arm),
        });

        var result = await scheduler.RunAsync(jobId, P(S("main", "dsh")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        // A provider refusal (here a quota) leaves nothing to try inside the explicit pool, so the catalog is opened.
        Assert.Equal(opens, result.Succeeded);
        Assert.Equal(opens ? ["dsh", "codex"] : ["dsh"], runner.Calls);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task VerifyOnlyAtEnd_skips_subtask_build_command_and_wave_checks()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" },
            new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" },
            new FakeWorkerOptions { Name = "fake-c", FileName = "c.txt" });
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");
        var options = new CapatazOptions { VerifyOnlyAtEnd = true, VerifyEachWave = true };
        var scheduler = SchedulerWith(h, options, WaveVerifierFor(h, options));
        var plan = P(
            S("A", "fake-a") with { VerifyAlone = false },
            S("B", "fake-b") with { VerifyAlone = false },
            S("C", "fake-c", "A", "B"));

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        foreach (var id in new[] { "A", "B", "C" })
        {
            var created = Single(await h.SubtaskEventsAsync(jobId, id), EventTypes.TaskCreated).GetPayload<TaskCreated>();
            Assert.Null(created.TestCommand);
        }
        Assert.DoesNotContain(await h.JobStreamEventsAsync(jobId), e => e.Type == JobEventTypes.WaveVerified);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task VerifyOnlyAtEnd_false_keeps_legacy_build_command_and_wave_checks()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2,
            new FakeWorkerOptions { Name = "fake-a", FileName = "a.txt" },
            new FakeWorkerOptions { Name = "fake-b", FileName = "b.txt" },
            new FakeWorkerOptions { Name = "fake-c", FileName = "c.txt" });
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 1");
        var options = new CapatazOptions { VerifyOnlyAtEnd = false, VerifyEachWave = true };
        var scheduler = SchedulerWith(h, options, WaveVerifierFor(h, options));
        var plan = P(
            S("A", "fake-a") with { VerifyAlone = false },
            S("B", "fake-b") with { VerifyAlone = false },
            S("C", "fake-c", "A", "B"));

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(JobScheduler.WaveVerifyFailed, result.FailureKind);
        var check = Assert.Single((await h.JobStreamEventsAsync(jobId))
            .Where(e => e.Type == JobEventTypes.WaveVerified).Select(e => e.GetPayload<WaveVerified>()));
        Assert.Equal(1, check.Wave);
        Assert.False(check.Passed);
    }

    private static async Task<string?> DirectSubtaskBuildCommandAsync(bool verifyOnlyAtEnd, string? testCommand)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = new FailOnceSubtaskRunner(new()
        {
            ["dsh"] = _ => new SubtaskOutcome("main", "t1", true, null, null),
        });
        var options = new CapatazOptions { VerifyOnlyAtEnd = verifyOnlyAtEnd };
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy,
            options: Microsoft.Extensions.Options.Options.Create(options), paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "dotnet build", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = ["dsh"],
            TestCommand = testCommand,
        });

        var result = await scheduler.RunAsync(jobId, P(S("main", "dsh")), job, 60, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.True(result.Succeeded, result.FailureReason);
        return runner.LastRequest!.BuildCommand;
    }

    [Fact]
    public async Task Direct_job_with_test_command_sends_no_build_command_to_the_subtask()
    {
        Assert.Null(await DirectSubtaskBuildCommandAsync(verifyOnlyAtEnd: true, testCommand: "dotnet test"));
    }

    [Fact]
    public async Task Direct_job_without_test_command_still_sends_the_build_command_when_verify_only_at_end_is_off()
    {
        Assert.Equal("dotnet build", await DirectSubtaskBuildCommandAsync(verifyOnlyAtEnd: false, testCommand: null));
    }

    private sealed class FailOnceSubtaskRunner(Dictionary<string, Func<SubtaskRunRequest, SubtaskOutcome>> handlers) : ISubtaskRunner
    {
        public List<string> Calls { get; } = [];
        public SubtaskRunRequest? LastRequest { get; private set; }

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            Calls.Add(request.Subtask.Worker);
            LastRequest = request;
            return Task.FromResult(handlers[request.Subtask.Worker](request));
        }
    }
}
