using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A failed check sends the work back to the same worker, in the same worktree, before the task ends.</summary>
public class WarmRepairTests
{
    private const string Request = "Change things";

    // Passes only when the commit has fixed.txt.
    private const string NeedsFix = "git cat-file -e HEAD:fixed.txt";

    /// <summary>Runs one edit per round (the last one again when they run out) and records how it was called.</summary>
    private class RoundsWorker(params Action<string>[] rounds) : IWorker
    {
        public string Name => "rounds";

        public List<(string Directory, string Prompt, WorkerSettings? Settings)> Calls { get; } = [];

        public Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls.Add((workingDirectory, prompt, settings));
            rounds[Math.Min(Calls.Count, rounds.Length) - 1](workingDirectory);
            return Task.FromResult(new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), "Done.", false, false,
                TimeSpan.FromSeconds(1), 0.01m, SessionId: $"session-{Calls.Count}"));
        }
    }

    private sealed class ResumableRoundsWorker(params Action<string>[] rounds) : RoundsWorker(rounds), IResumableWorker
    {
        public bool CanResume(WorkerSettings? settings) => true;
        public bool SteersOnlyKeptSessions { get; init; }
    }

    private static Action<string> Write(string file, string content = "x") =>
        directory => File.WriteAllText(Path.Combine(directory, file), content + "\n");

    private static async Task<(TaskState State, IReadOnlyList<TaskEvent> Events)> RunAsync(
        IWorker worker, string? testCommand, string? checkCommand = null, Action<CapatazOptions>? configure = null)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var options = new CapatazOptions();
        configure?.Invoke(options);
        var orchestrator = Build.TaskOrchestrator(
            harness.Store, harness.Hub, new WorkerRegistry([worker]), harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, options: Options.Create(options));
        var taskId = Guid.CreateVersion7().ToString("N");
        await harness.Store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, Request, worker.Name, testCommand, 120, "HEAD", repo.InitialCommit, CheckCommand: checkCommand));

        await orchestrator.RunAsync(taskId, CancellationToken.None, CancellationToken.None);

        var events = await harness.Store.ReadAsync(taskId);
        return (TaskProjection.Fold(events)!, events);
    }

    private static TaskCompleted Completed(IEnumerable<TaskEvent> events) =>
        Assert.Single(events, e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>();

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_failed_check_sends_the_same_worker_back_to_the_same_worktree()
    {
        var worker = new RoundsWorker(Write("broken.txt"), Write("fixed.txt"));

        var (state, events) = await RunAsync(worker, NeedsFix);

        Assert.Equal(new TaskCompleted(true), Completed(events));
        Assert.Equal(2, worker.Calls.Count);
        Assert.Equal(worker.Calls[0].Directory, worker.Calls[1].Directory);
        Assert.Single(events, e => e.Type == EventTypes.WorktreeCreated);
        var warm = Assert.Single(events, e => e.Type == EventTypes.WarmRepairStarted).GetPayload<WarmRepairStarted>();
        Assert.Equal((1, NeedsFix), (warm.Attempt, warm.Command));
        Assert.StartsWith(Request, worker.Calls[1].Prompt);
        Assert.EndsWith(WorkerPrompts.EditOnly, worker.Calls[1].Prompt);
        // The task delivers the files, and carries the cost, of both rounds.
        Assert.Equal(["broken.txt", "fixed.txt"], state.Changes!.Files);
        Assert.Equal(0.02m, state.WorkerResult!.EstimatedCostUsd);
        Assert.Equal(2000, state.WorkerResult.DurationMs);
        Assert.Equal(20, state.WorkerResult.Tokens!.InputTokens);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_second_run_is_guarded_too()
    {
        // A compile check would accept a skipped test, so it is the case that needs the guard most.
        var worker = new RoundsWorker(Write("broken.txt"), directory =>
        {
            Directory.CreateDirectory(Path.Combine(directory, "tests"));
            Write(Path.Combine("tests", "NewTests.cs"), "public class NewTests { [Fact(Skip = \"later\")] public void A() { } }")(directory);
            Write("fixed.txt")(directory);
        });

        var (state, events) = await RunAsync(worker, testCommand: null, checkCommand: NeedsFix);

        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        Assert.StartsWith("test tamper:", state.Reason);
        Assert.Single(events, e => e.Type == EventTypes.VerifyStarted);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task After_the_last_warm_attempt_the_task_ends_as_before()
    {
        var rounds = 0;
        var worker = new RoundsWorker(directory => Write("broken.txt", $"round {++rounds}")(directory));

        var (_, events) = await RunAsync(worker, NeedsFix, configure: o => o.Repair.WarmAttempts = 2);

        Assert.False(Completed(events).Approved);
        Assert.Equal(3, worker.Calls.Count);
        Assert.Equal(2, events.Count(e => e.Type == EventTypes.WarmRepairStarted));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_compile_check_never_rejects_the_task()
    {
        // The second round changes nothing, so the first one's commit is delivered.
        var worker = new RoundsWorker(Write("broken.txt"), _ => { });

        var (state, events) = await RunAsync(worker, testCommand: null, checkCommand: NeedsFix);

        Assert.Equal(new TaskCompleted(true, false), Completed(events));
        Assert.Equal(2, worker.Calls.Count);
        Assert.Equal(["broken.txt"], state.Changes!.Files);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_worker_that_resumes_gets_only_the_failure_in_its_session()
    {
        var worker = new ResumableRoundsWorker(Write("broken.txt"), Write("fixed.txt"));

        await RunAsync(worker, NeedsFix);

        Assert.True(worker.Calls[0].Settings!.KeepSession);
        Assert.Null(worker.Calls[0].Settings!.ResumeSession);
        Assert.Equal("session-1", worker.Calls[1].Settings!.ResumeSession);
        Assert.DoesNotContain(Request, worker.Calls[1].Prompt);
    }

    /// <summary>A job of one subtask has no command of its own (the tests run on the integration), and is corrected all the same.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_command_the_session_is_kept_only_for_the_worker_that_needs_it_to_be_corrected(bool needsIt)
    {
        var worker = new ResumableRoundsWorker(Write("a.txt")) { SteersOnlyKeptSessions = needsIt };

        await RunAsync(worker, testCommand: null, configure: o => o.Trajectory.MaxNoChangeNudges = 0);

        Assert.Equal(needsIt, Assert.Single(worker.Calls).Settings?.KeepSession ?? false);
    }

    [Theory]
    [InlineData(true, "exit 0")]
    [InlineData(false, null)]
    public async Task A_subtask_without_a_build_command_carries_the_jobs_compile_check(bool verifyAlone, string? expected)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var (jobId, job) = await h.CreateJobAsync(repo, buildCommand: "exit 0");
        var plan = new Plan([new Subtask("A", "A", "Do A", [], [], "done", "fake", VerifyAlone: verifyAlone)]);

        await h.Scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        var created = Assert.Single(await h.SubtaskEventsAsync(jobId, "A"), e => e.Type == EventTypes.TaskCreated).GetPayload<TaskCreated>();
        Assert.Null(created.TestCommand);
        Assert.Equal(expected, created.CheckCommand);
    }
}
