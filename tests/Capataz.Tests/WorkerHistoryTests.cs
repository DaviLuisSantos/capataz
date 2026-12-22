using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class WorkerHistoryTests
{
    private const string Repo = @"C:\work\repo";
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly TaskCompleted Approved = new(true);

    private static WorkerHistory History(UsageEnv env, int minRuns = 1, int days = 30)
    {
        env.Time.Now = Now;
        var options = new CapatazOptions();
        options.Router.HistoryMinRuns = minRuns;
        options.Router.HistoryDays = days;
        return new WorkerHistory(env.Store, Options.Create(options), env.Time, NullLogger<WorkerHistory>.Instance);
    }

    /// <summary>Forwards to the real store; reads of the log wait for <see cref="Gate"/> once <see cref="Hold"/> is set.</summary>
    private sealed class GatedStore(IEventStore inner) : IEventStore
    {
        public volatile bool Hold;
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) =>
            inner.AppendAsync(taskId, type, payload, ct);

        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) =>
            inner.AppendAsync(streamId, type, payload, scope, ct);

        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            inner.ReadAsync(taskId, afterSeq, ct);

        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) =>
            inner.ReadJobAsync(jobId, afterId, ct);

        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => inner.ListJobIdsAsync(ct);

        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => inner.ListTaskIdsAsync(ct);

        public async Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
            if (Hold)
                await Gate.Task;
            return await inner.ReadByTypesAsync(types, from, to, ct);
        }
    }

    [Fact]
    public async Task An_expired_cache_returns_the_previous_value_at_once_and_then_the_new_one()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var store = new GatedStore(env.Store);
        var options = new CapatazOptions();
        options.Router.HistoryMinRuns = 1;
        env.Time.Now = Now;
        var history = new WorkerHistory(store, Options.Create(options), env.Time, NullLogger<WorkerHistory>.Instance);
        await RunAsync(env, Approved);
        env.Time.Now = Now;
        Assert.Equal(1, (await ThisRepoAsync(history))!.Runs);

        await RunAsync(env, Approved);
        store.Hold = true;
        env.Time.Now = Now.AddSeconds(61);

        // The read is blocked: only the previous value can answer.
        Assert.Equal(1, (await ThisRepoAsync(history))!.Runs);

        store.Gate.SetResult();
        await history.PendingRefresh;
        Assert.Equal(2, (await ThisRepoAsync(history))!.Runs);
    }

    /// <summary>Writes the events of one task; a null <paramref name="end"/> leaves it running.</summary>
    private static async Task RunAsync(UsageEnv env, object? end, string worker = "codex", string repo = Repo, bool question = false,
        long durationMs = 1000, string? jobId = null, DateTimeOffset? at = null)
    {
        env.Time.Now = at ?? Now.AddHours(-1);
        var id = Guid.NewGuid().ToString("N");
        var prompt = question ? "why?\n\n" + WorkerPrompts.ReadOnly : "change it";
        var created = new TaskCreated(repo, prompt, worker, null, 60, "main", "abc");
        if (jobId is null)
            await env.Store.AppendAsync(id, EventTypes.TaskCreated, created);
        else
            await env.Store.AppendAsync(id, EventTypes.TaskCreated, created, new EventScope(jobId, id));
        await env.Store.AppendAsync(id, EventTypes.WorkerStarted, new WorkerStarted(worker));
        await env.Store.AppendAsync(id, EventTypes.WorkerFinished, new WorkerFinished(0, null, durationMs, false, false, null));
        switch (end)
        {
            case TaskCompleted completed:
                await env.Store.AppendAsync(id, EventTypes.TaskCompleted, completed);
                break;
            case TaskFailed failed:
                await env.Store.AppendAsync(id, EventTypes.TaskFailed, failed);
                break;
            case TaskCancelled cancelled:
                await env.Store.AppendAsync(id, EventTypes.TaskCancelled, cancelled);
                break;
        }
    }

    private static Task JobTestAsync(UsageEnv env, string jobId, bool passed) =>
        env.Store.AppendAsync(jobId, JobEventTypes.JobVerifyFinished,
            new JobVerifyFinished(passed, passed ? 0 : 1, false, []), new EventScope(jobId, null));

    private static async Task<HistorySignal?> ThisRepoAsync(WorkerHistory history) =>
        (await history.GetAsync(Repo, CancellationToken.None)).SingleOrDefault(s => s.ThisRepo);

    /// <summary>The signals without their Wilson interval, which depends on the exact age of each run.</summary>
    private static IEnumerable<HistorySignal> Counts(IEnumerable<HistorySignal> signals) =>
        signals.Select(s => s with { WilsonLow = 0, WilsonHigh = 1 });

    [Fact]
    public async Task An_approved_task_is_a_success()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved);

        var signals = await History(env).GetAsync(Repo, CancellationToken.None);

        Assert.Equal(
            [new HistorySignal("codex", false, true, 1, 1, 1000), new HistorySignal("codex", false, false, 1, 1, 1000)],
            Counts(signals));
    }

    [Fact]
    public async Task A_rejected_task_is_a_failure()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, new TaskCompleted(false));

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal((1, 0), (signal!.Runs, signal.Succeeded));
    }

    [Theory]
    [InlineData("Worker timed out after 60s; process tree killed.", false)]
    [InlineData("Worker timed out after 60s; process tree killed.", true)]
    [InlineData("max_steps: step limit reached", false)]
    [InlineData("max_steps: step limit reached", true)]
    [InlineData("Worker finished without changing any file.", false)]
    [InlineData("Worker exited with code 2 without changing any file.", false)]
    [InlineData("Worker exited with code 1: it stopped without changing any file", true)]
    [InlineData("Worker exited with code 1 without an answer.", true)]
    [InlineData("Worker finished without an answer.", true)]
    [InlineData("stuck_loop: the same command repeated", false)]
    [InlineData("worker_denied: permission denied", false)]
    [InlineData("Worker finished without changing any file: Nothing to do.", false)]
    [Trait("Category", "Slow")]
    public async Task Worker_failures_are_counted(string reason, bool question)
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, new TaskFailed(reason), question: question);

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal((question, 1, 0), (signal!.Question, signal.Runs, signal.Succeeded));
    }

    [Theory]
    [InlineData("interrupted", false)]
    [InlineData("interrupted (server shutting down)", false)]
    [InlineData("Unexpected error: boom", false)]
    [InlineData("merge conflict with capataz/a: x.cs", false)]
    [InlineData("Unknown worker 'codex'.", false)]
    public async Task Other_failures_are_not_counted(string reason, bool question)
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, new TaskFailed(reason), question: question);

        Assert.Empty(await History(env).GetAsync(Repo, CancellationToken.None));
    }

    [Fact]
    public async Task Cancelled_unfinished_and_no_change_tasks_are_not_counted()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, new TaskCancelled("Cancelled by request."));
        await RunAsync(env, null);
        await RunAsync(env, new TaskCompleted(true, false, WorkerFailures.NoChangesWarning, NoChanges: true));
        await RunAsync(env, new TaskCompleted(true, false, WorkerFailures.NoChangesWarning, NoChanges: true), jobId: "job");
        await JobTestAsync(env, "job", passed: false);

        Assert.Empty(await History(env).GetAsync(Repo, CancellationToken.None));
    }

    [Fact]
    public async Task Partial_tasks_are_not_counted()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, new TaskCompleted(true, Partial: "the rest"));
        await RunAsync(env, new TaskCompleted(true, false, Partial: "the rest"), jobId: "job");
        await JobTestAsync(env, "job", passed: false);

        Assert.Empty(await History(env).GetAsync(Repo, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    public async Task The_first_test_of_the_job_decides_its_subtasks(bool first, bool second, int succeeded)
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved, jobId: "job");
        await JobTestAsync(env, "job", first);
        await JobTestAsync(env, "job", second);

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal((1, succeeded), (signal!.Runs, signal.Succeeded));
    }

    [Fact]
    public async Task A_failed_job_test_does_not_affect_other_jobs()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved, jobId: "bad");
        await RunAsync(env, Approved, jobId: "good");
        await RunAsync(env, Approved);
        await JobTestAsync(env, "bad", passed: false);
        await JobTestAsync(env, "good", passed: true);

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal((3, 2), (signal!.Runs, signal.Succeeded));
    }

    [Fact]
    public async Task The_worker_is_the_last_one_started()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        env.Time.Now = Now.AddHours(-1);
        await env.Store.AppendAsync("t", EventTypes.TaskCreated, new TaskCreated(Repo, "change it", "dsh", null, 60, "main", "abc"));
        await env.Store.AppendAsync("t", EventTypes.WorkerStarted, new WorkerStarted("codex"));
        await env.Store.AppendAsync("t", EventTypes.WorkerStarted, new WorkerStarted("claude"));
        await env.Store.AppendAsync("t", EventTypes.TaskCompleted, Approved);

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal(("claude", 0L), (signal!.Worker, signal.MedianDurationMs));
    }

    [Fact]
    public async Task Without_a_started_worker_the_created_one_is_used()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        env.Time.Now = Now.AddHours(-1);
        await env.Store.AppendAsync("t", EventTypes.TaskCreated, new TaskCreated(Repo, "change it", "dsh", null, 60, "main", "abc"));
        await env.Store.AppendAsync("t", EventTypes.TaskCompleted, Approved);

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal("dsh", signal!.Worker);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Groups_by_worker_and_by_question_with_the_median_duration()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved, durationMs: 900);
        await RunAsync(env, Approved, durationMs: 100);
        await RunAsync(env, new TaskCompleted(false), durationMs: 200);
        await RunAsync(env, Approved, question: true, durationMs: 10);
        await RunAsync(env, Approved, question: true, durationMs: 31);
        await RunAsync(env, Approved, worker: "dsh", durationMs: 7);

        var signals = await History(env).GetAsync(Repo, CancellationToken.None);

        Assert.Equal(
            [
                new HistorySignal("codex", false, true, 3, 2, 200),
                new HistorySignal("codex", true, true, 2, 2, 20),
                new HistorySignal("dsh", false, true, 1, 1, 7),
            ],
            Counts(signals.Where(s => s.ThisRepo)));
    }

    [Fact]
    public async Task Only_tasks_finished_within_the_window_are_counted()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved, at: Now.AddDays(-8));
        await RunAsync(env, new TaskCompleted(false), at: Now.AddDays(-6));

        var signal = await ThisRepoAsync(History(env, days: 7));

        Assert.Equal((1, 0), (signal!.Runs, signal.Succeeded));
    }

    [Fact]
    public async Task A_task_created_before_the_window_counts_when_it_finishes_inside_it()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        env.Time.Now = Now.AddDays(-40);
        await env.Store.AppendAsync("t", EventTypes.TaskCreated, new TaskCreated(Repo, "change it", "codex", null, 60, "main", "abc"));
        env.Time.Now = Now.AddDays(-1);
        await env.Store.AppendAsync("t", EventTypes.TaskCompleted, Approved);

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal(1, signal!.Runs);
    }

    [Fact]
    public async Task A_group_needs_the_minimum_number_of_runs()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved);
        await RunAsync(env, Approved);
        await RunAsync(env, Approved, repo: @"C:\work\other");
        await RunAsync(env, new TaskCancelled("Cancelled by request."));
        await RunAsync(env, Approved, worker: "dsh");
        await RunAsync(env, Approved, worker: "dsh");

        var signals = await History(env, minRuns: 3).GetAsync(Repo, CancellationToken.None);

        Assert.Equal([new HistorySignal("codex", false, false, 3, 3, 1000)], Counts(signals));
    }

    [Theory]
    [InlineData(@"C:\work\repo\")]
    [InlineData("C:/work/repo")]
    [InlineData("c:/Work/REPO/")]
    public async Task Repository_paths_are_compared_normalized(string stored)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Drive letters and backslashes are Windows paths; elsewhere only the trailing separator and "." differ.
            Assert.Equal(ArmStatistics.RepoKey("/work/repo"), ArmStatistics.RepoKey("/work/repo/"));
            Assert.Equal(ArmStatistics.RepoKey("/work/repo"), ArmStatistics.RepoKey("/work/./repo"));
            return;
        }
        using var env = await UsageEnv.CreateAsync(Now);
        await RunAsync(env, Approved, repo: stored);
        await RunAsync(env, new TaskCompleted(false), repo: @"C:\work\repo2");

        var signals = await History(env).GetAsync(Repo, CancellationToken.None);

        Assert.Equal(
            [new HistorySignal("codex", false, true, 1, 1, 1000), new HistorySignal("codex", false, false, 2, 1, 1000)],
            Counts(signals));
    }

    [Fact]
    public async Task Older_runs_weigh_less_and_the_signal_carries_the_wilson_interval()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        // One half-life old: each weighs 0.5.
        await RunAsync(env, new TaskCompleted(false), at: Now.AddDays(-21));
        await RunAsync(env, new TaskCompleted(false), at: Now.AddDays(-21));
        await RunAsync(env, Approved, at: Now);

        var signal = await ThisRepoAsync(History(env));

        var (low, high) = ArmStatistics.Wilson(1, 2);
        Assert.Equal((2, 1), (signal!.Runs, signal.Succeeded));
        Assert.Equal(low, signal.WilsonLow, 6);
        Assert.Equal(high, signal.WilsonHigh, 6);
    }

    [Fact]
    public async Task An_error_while_the_worker_ran_is_a_failure()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        env.Time.Now = Now.AddHours(-1);
        await env.Store.AppendAsync("t", EventTypes.TaskCreated, new TaskCreated(Repo, "change it", "codex", null, 60, "main", "abc"));
        await env.Store.AppendAsync("t", EventTypes.WorkerStarted, new WorkerStarted("codex"));
        await env.Store.AppendAsync("t", EventTypes.TaskFailed, new TaskFailed("Unexpected error: boom"));

        var signal = await ThisRepoAsync(History(env));

        Assert.Equal((1, 0), (signal!.Runs, signal.Succeeded));
    }

    [Fact]
    public async Task Observations_describe_each_executed_task()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var at = Now.AddDays(-40);
        env.Time.Now = at;
        await env.Store.AppendAsync("t", EventTypes.TaskCreated,
            new TaskCreated(Repo, "change it", "codex", null, 60, "main", "abc", Model: "GPT-5"));
        await env.Store.AppendAsync("t", EventTypes.WorkerStarted, new WorkerStarted("codex"));
        await env.Store.AppendAsync("t", EventTypes.WorkerFinished, new WorkerFinished(1, null, 2500, false, false, null, 0.25m));
        await env.Store.AppendAsync("t", EventTypes.TaskFailed, new TaskFailed("Worker exited with code 1 without changing any file."));
        var history = History(env);

        // HistoryDays only limits the signals; the observations are cut by the caller.
        var observations = await history.ObservationsAsync(at, CancellationToken.None);

        Assert.Equal(
            [new ArmObservation("codex:gpt-5", "codex", "GPT-5", "change", ArmStatistics.RepoKey(Repo), false, 0.25m, 2500, at, "change it")],
            observations);
        Assert.Empty(await history.ObservationsAsync(at.AddSeconds(1), CancellationToken.None));
        Assert.Empty(await history.GetAsync(Repo, CancellationToken.None));
    }

    [Theory]
    [InlineData("codex", "high", "low", "high")] // the one the run reported
    [InlineData("codex", null, "low", "low")] // older log: the task's
    [InlineData("claude", null, "low", null)] // another worker ran: the task's effort was not for it
    public async Task Observations_carry_the_effort_of_the_run(string ran, string? started, string? created, string? expected)
    {
        using var env = await UsageEnv.CreateAsync(Now);
        env.Time.Now = Now;
        await env.Store.AppendAsync("t", EventTypes.TaskCreated,
            new TaskCreated(Repo, "change it", "codex", null, 60, "main", "abc", Effort: created));
        await env.Store.AppendAsync("t", EventTypes.WorkerStarted, new WorkerStarted(ran, Effort: started));
        await env.Store.AppendAsync("t", EventTypes.WorkerFinished, new WorkerFinished(0, null, 2500, false, false, null, null));
        await env.Store.AppendAsync("t", EventTypes.TaskCompleted, Approved);

        var observation = Assert.Single(await History(env).ObservationsAsync(Now, CancellationToken.None));

        Assert.Equal(expected, observation.Effort);
        Assert.Equal(ran, observation.ArmId);
    }

    [Fact]
    public async Task The_log_is_read_again_after_one_minute()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var history = History(env);
        await RunAsync(env, Approved);
        env.Time.Now = Now;
        Assert.Equal(1, (await ThisRepoAsync(history))!.Runs);

        await RunAsync(env, Approved);
        env.Time.Now = Now.AddSeconds(59);
        Assert.Equal(1, (await ThisRepoAsync(history))!.Runs);

        env.Time.Now = Now.AddSeconds(60);
        // The old value answers and the log is read again in the background.
        Assert.Equal(1, (await ThisRepoAsync(history))!.Runs);
        await history.PendingRefresh;
        Assert.Equal(2, (await ThisRepoAsync(history))!.Runs);
    }
}
