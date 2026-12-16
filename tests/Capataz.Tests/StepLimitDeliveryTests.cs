using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>What a task delivers when the worker hits its step limit, and how a read-only (question) task ends.</summary>
public class StepLimitDeliveryTests
{
    private static readonly TimeSpan TestTimeout = TestTimeouts.Flow;

    private static FakeWorkerOptions Worker(bool stepLimit = false, bool makeChanges = true, int exitCode = 0, string? message = null, bool timedOut = false) =>
        new()
        {
            Name = "fake-steps",
            FileName = "A.txt",
            StepLimitHit = stepLimit,
            TimedOut = timedOut,
            MakeChanges = makeChanges,
            ExitCode = exitCode,
            FinalMessage = message,
        };

    private static async Task<(SubtaskOutcome Outcome, List<TaskEvent> Events)> RunAsync(
        FakeWorkerOptions worker, string? buildCommand, bool question = false)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(1, worker);
        var (jobId, _) = await h.CreateJobAsync(repo);
        var runner = new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub);
        var request = new SubtaskRunRequest(
            jobId,
            new Subtask("A", "Title A", "Do A", [], [], "done", worker.Name),
            repo.Path,
            "Build the thing",
            "HEAD",
            repo.InitialCommit,
            JobScheduler.BranchName(jobId, "A"),
            [],
            buildCommand,
            60,
            question);

        var outcome = await runner.RunAsync(request, CancellationToken.None).WaitAsync(TestTimeout);
        return (outcome, await h.SubtaskEventsAsync(jobId, "A"));
    }

    private static T Payload<T>(IEnumerable<TaskEvent> events, string type) => events.Single(e => e.Type == type).GetPayload<T>();

    [Fact]
    public async Task Step_limit_with_passing_verification_delivers_with_a_warning()
    {
        var (outcome, events) = await RunAsync(Worker(stepLimit: true), "exit 0");

        Assert.True(outcome.Succeeded, outcome.Reason);
        Assert.NotNull(outcome.Commit);
        Assert.Contains("A.txt", Payload<ChangesCommitted>(events, EventTypes.ChangesCommitted).Files);
        Assert.True(Payload<VerifyFinished>(events, EventTypes.VerifyFinished).Passed);
        Assert.Equal(new TaskCompleted(true, true, WorkerFailures.StepLimitWarning),
            Payload<TaskCompleted>(events, EventTypes.TaskCompleted));
    }

    [Fact]
    public async Task Step_limit_with_failing_verification_fails_as_max_steps()
    {
        var (outcome, events) = await RunAsync(Worker(stepLimit: true), "exit 1");

        Assert.False(outcome.Succeeded);
        Assert.StartsWith("max_steps: ", outcome.Reason);
        Assert.NotNull(outcome.Commit);
        Assert.False(Payload<VerifyFinished>(events, EventTypes.VerifyFinished).Passed);
        Assert.StartsWith("max_steps: ", Payload<TaskFailed>(events, EventTypes.TaskFailed).Reason);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.TaskCompleted);
    }

    [Fact]
    public async Task Step_limit_without_a_command_delivers_unverified_with_a_warning()
    {
        var (outcome, events) = await RunAsync(Worker(stepLimit: true), null);

        Assert.True(outcome.Succeeded, outcome.Reason);
        Assert.NotNull(outcome.Commit);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.VerifyStarted);
        Assert.Equal(new TaskCompleted(true, false, WorkerFailures.StepLimitWarning),
            Payload<TaskCompleted>(events, EventTypes.TaskCompleted));
    }

    [Fact]
    public async Task Step_limit_without_changes_fails_as_max_steps()
    {
        var (outcome, events) = await RunAsync(Worker(stepLimit: true, makeChanges: false), "exit 0");

        Assert.False(outcome.Succeeded);
        Assert.StartsWith("max_steps: ", outcome.Reason);
        Assert.DoesNotContain(events, e => e.Type is EventTypes.ChangesCommitted or EventTypes.VerifyStarted);
    }

    [Fact]
    public async Task Read_only_task_completes_with_the_answer_without_commit_or_verification()
    {
        // The fake worker writes a file anyway: it must be discarded, and the failing command must not run.
        var (outcome, events) = await RunAsync(Worker(message: "The answer."), "exit 1", question: true);

        Assert.True(outcome.Succeeded, outcome.Reason);
        Assert.Null(outcome.Commit);
        Assert.Equal("The answer.", Payload<WorkerFinished>(events, EventTypes.WorkerFinished).FinalMessage);
        Assert.Equal(new TaskCompleted(true, false), Payload<TaskCompleted>(events, EventTypes.TaskCompleted));
        AssertNothingDelivered(events);
    }

    [Theory]
    [InlineData(true, 0, "partial text", "max_steps: ")]
    [InlineData(false, 0, "  ", "Worker finished without an answer.")]
    [InlineData(false, 3, "boom", "Worker exited with code 3")]
    public async Task Read_only_task_without_a_complete_answer_fails(bool stepLimit, int exitCode, string message, string reason)
    {
        var (outcome, events) = await RunAsync(
            Worker(stepLimit, exitCode: exitCode, message: message), "exit 0", question: true);

        Assert.False(outcome.Succeeded);
        Assert.StartsWith(reason, Payload<TaskFailed>(events, EventTypes.TaskFailed).Reason);
        AssertNothingDelivered(events);
    }

    [Fact]
    public void Question_prompt_is_read_only()
    {
        var request = new SubtaskRunRequest(
            "job", new Subtask("A", "Title A", "Do A", [], [], "done", "dsh"), "repo", "  Onde fica o slug?  ",
            "HEAD", "abc", "branch", [], null, 60, Question: true);

        var prompt = SubtaskPrompt.Build(request);

        Assert.Contains("Onde fica o slug?", prompt);
        Assert.EndsWith(WorkerPrompts.ReadOnly, prompt);
        Assert.DoesNotContain(WorkerPrompts.EditOnly, prompt);
        Assert.Equal(prompt, WorkerPrompts.EnsureEditOnly(prompt));
    }

    [Fact]
    public async Task Timeout_with_partial_changes_commits_and_fails_as_max_steps()
    {
        var (outcome, events) = await RunAsync(Worker(timedOut: true, makeChanges: true), null);

        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Commit);
        Assert.StartsWith("max_steps: ", outcome.Reason);
        Assert.Contains("A.txt", Payload<ChangesCommitted>(events, EventTypes.ChangesCommitted).Files);
        Assert.StartsWith("max_steps: ", Payload<TaskFailed>(events, EventTypes.TaskFailed).Reason);
    }

    [Fact]
    public async Task Timeout_without_changes_keeps_timeout_failure_without_commit()
    {
        var (outcome, events) = await RunAsync(Worker(timedOut: true, makeChanges: false), null);

        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.Commit);
        Assert.StartsWith("Worker timed out after ", outcome.Reason);
        AssertNothingDelivered(events);
    }

    private static void AssertNothingDelivered(IEnumerable<TaskEvent> events) =>
        Assert.DoesNotContain(events, e => e.Type
            is EventTypes.ChangesCommitted or EventTypes.DependenciesSynced or EventTypes.VerifyStarted);
}
