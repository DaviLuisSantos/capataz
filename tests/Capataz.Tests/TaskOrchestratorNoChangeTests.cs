using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>A worker that ends a change task without changing anything is sent back in its session before the task fails.</summary>
public class TaskOrchestratorNoChangeTests
{
    /// <summary>Changes nothing until <paramref name="editsAt"/> runs were made; 0 = never.</summary>
    /// <param name="later">What it says from the second run on; null = the same as in the first.</param>
    private sealed class LazyWorker(int editsAt, string? later = null) : IWorker, IResumableWorker
    {
        public string Name => "lazy";
        public List<(string Prompt, string? Resume)> Calls { get; } = [];
        public bool CanResume(WorkerSettings? settings) => true;

        public Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Calls.Add((prompt, settings?.ResumeSession));
            if (Calls.Count == editsAt)
                File.WriteAllText(Path.Combine(workingDirectory, "done.txt"), "x\n");
            return Task.FromResult(new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), Calls.Count > 1 && later is not null ? later : "I looked at it.", false, false,
                TimeSpan.FromSeconds(1), 0.01m, SessionId: "s1"));
        }
    }

    private static async Task<(TaskState State, IReadOnlyList<TaskEvent> Events)> RunAsync(IWorker worker)
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        var orchestrator = Build.TaskOrchestrator(
            harness.Store, harness.Hub, new WorkerRegistry([worker]), harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance);
        var taskId = Guid.CreateVersion7().ToString("N");
        await harness.Store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "Change things", worker.Name, null, 120, "HEAD", repo.InitialCommit));
        await orchestrator.RunAsync(taskId, CancellationToken.None, CancellationToken.None);
        var events = await harness.Store.ReadAsync(taskId);
        return (TaskProjection.Fold(events)!, events);
    }

    [Fact]
    public async Task No_change_exit_triggers_nudge_on_resumable_worker_before_failing()
    {
        var worker = new LazyWorker(editsAt: 2);

        var (state, events) = await RunAsync(worker);

        Assert.Equal(CapatazTaskStatus.Approved, state.Status);
        Assert.Equal(["done.txt"], state.Changes!.Files);
        Assert.Equal([null, "s1"], worker.Calls.Select(c => c.Resume));
        Assert.StartsWith(WorkerPrompts.NoChangeNudge, worker.Calls[1].Prompt);
        Assert.Single(events, e => e.Type == EventTypes.WorktreeCreated);
        Assert.Single(events, e => e.Type == EventTypes.WorkerNudged);
        Assert.Equal(0.02m, state.WorkerResult!.EstimatedCostUsd);
    }

    [Fact]
    public async Task A_worker_that_acted_outside_the_repository_says_so_when_sent_back_and_makes_no_file()
    {
        var worker = new LazyWorker(editsAt: 0, later: "Added one movie now; two were already there.\n\nSTATUS: done_outside - added one movie");

        var (state, events) = await RunAsync(worker);

        Assert.Equal((CapatazTaskStatus.Approved, true), (state.Status, state.NoChanges));
        Assert.Equal(2, worker.Calls.Count);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.ChangesCommitted);
        Assert.Equal(new TaskCompleted(true, false, $"{WorkerFailures.DoneOutsideWarning}: added one movie", NoChanges: true, DoneOutside: true),
            events.Single(e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>());
    }

    [Fact]
    public async Task Exhausted_no_change_nudges_emit_no_changes_confirmed()
    {
        var worker = new LazyWorker(editsAt: 0);

        var (state, _) = await RunAsync(worker);

        Assert.Equal(CapatazTaskStatus.Failed, state.Status);
        Assert.StartsWith(WorkerFailures.NoChangesConfirmed, state.Reason);
        // What the scheduler reads to send it to the repair of a worker that changed nothing.
        Assert.Contains("without changing any file", state.Reason);
        Assert.Equal(3, worker.Calls.Count);
    }
}
