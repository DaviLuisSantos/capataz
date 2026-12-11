using System.Collections.Concurrent;
using Capataz.Core.Orchestration;
using Capataz.Core.Processes;
using Capataz.Core.Tasks;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>The task runner shares the process slots with the auxiliary processes (repair, direct answer, critic).</summary>
public class TaskRunnerSlotsTests
{
    /// <summary>
    /// A fake worker that counts how many runs overlap. With <paramref name="waitForPeer"/>, a run waits (up to the flow
    /// timeout) for a second one to start before finishing, so the overlap does not depend on how long a worktree takes to
    /// create on this machine.
    /// </summary>
    private sealed class ProbeWorker(bool waitForPeer = false) : IWorker
    {
        private readonly FakeWorker _inner = new(new FakeWorkerOptions { Delay = TimeSpan.FromMilliseconds(300) });
        private readonly TaskCompletionSource _peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;
        private int _started;
        private int _peak;

        public string Name => "fake";
        public ConcurrentQueue<string> Prompts { get; } = new();
        public int Started => Volatile.Read(ref _started);
        public int Peak => Volatile.Read(ref _peak);

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            Prompts.Enqueue(prompt);
            Interlocked.Increment(ref _started);
            var now = Interlocked.Increment(ref _running);
            int seen;
            while ((seen = Volatile.Read(ref _peak)) < now && Interlocked.CompareExchange(ref _peak, now, seen) != seen) { }
            if (now >= 2)
                _peer.TrySetResult();
            try
            {
                if (waitForPeer)
                    await _peer.Task.WaitAsync(TestTimeouts.Flow, cancellationToken);
                return await _inner.RunAsync(workingDirectory, prompt, timeLimit, onProgress, cancellationToken, settings);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;

        public required CoreHarness Harness { get; init; }
        public required ProbeWorker Worker { get; init; }
        public required TaskService Tasks { get; init; }
        public required TaskRunner Runner { get; init; }
        public required ProcessSlots Slots { get; init; }
        public required TaskQueue Queue { get; init; }
        /// <summary>Records tasks without handing them to the runner, so a test can enqueue them with a priority.</summary>
        public required TaskService Unqueued { get; init; }

        public static async Task<Rig> CreateAsync(CoreHarness harness, int slots, int loops, bool waitForPeer = false)
        {
            var worker = new ProbeWorker(waitForPeer);
            var registry = new WorkerRegistry([worker]);
            var queue = new TaskQueue();
            var orchestrator = new TaskOrchestrator(
                harness.Store, harness.Hub, registry, harness.Worktrees, new Verifier(harness.Worktrees), harness.Paths,
                TimeProvider.System, NullLogger<TaskOrchestrator>.Instance,
                new DependencySync(TestDependencySync.Options, harness.Worktrees), harness.QuestionWorktrees);
            var processSlots = new ProcessSlots(slots);
            var rig = new Rig
            {
                Harness = harness,
                Worker = worker,
                Slots = processSlots,
                Queue = queue,
                Unqueued = new TaskService(harness.Store, new TaskQueue(), registry, harness.Worktrees, harness.Guard),
                Tasks = new TaskService(harness.Store, queue, registry, harness.Worktrees, harness.Guard),
                Runner = new TaskRunner(queue, orchestrator, loops, NullLogger<TaskRunner>.Instance, processSlots),
            };
            rig._loop = Task.Run(() => rig.Runner.RunAsync(rig._stop.Token));
            await Task.Yield();
            return rig;
        }

        public async Task<string> CreateTaskAsync(TempGitRepo repo)
        {
            var created = await Tasks.CreateAsync(new CreateTaskRequest(repo.Path, "Do it", "fake", "git status", 60, null));
            return created.Id;
        }

        public async Task<string> EnqueueTaskAsync(TempGitRepo repo, string prompt, TaskPriority priority)
        {
            var created = await Unqueued.CreateAsync(new CreateTaskRequest(repo.Path, prompt, "fake", "git status", 60, null));
            Queue.Enqueue(created.Id, priority);
            return created.Id;
        }

        public Task<bool> TerminalAsync(string id) =>
            Harness.WaitUntilAsync(async () => (await Tasks.GetAsync(id))!.IsTerminal);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _loop.WaitAsync(TestTimeouts.Flow);
            }
            catch (Exception)
            {
                // Shutting down; nothing useful to report.
            }
            _stop.Dispose();
        }
    }

    [Fact]
    public async Task With_one_slot_two_loops_run_their_tasks_one_at_a_time()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        await using var rig = await Rig.CreateAsync(harness, slots: 1, loops: 2);

        var first = await rig.CreateTaskAsync(repo);
        var second = await rig.CreateTaskAsync(repo);

        Assert.True(await rig.TerminalAsync(first));
        Assert.True(await rig.TerminalAsync(second));
        Assert.Equal(2, rig.Worker.Started);
        Assert.Equal(1, rig.Worker.Peak);
    }

    [Fact]
    public async Task A_task_waits_while_an_auxiliary_process_holds_the_only_slot()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        await using var rig = await Rig.CreateAsync(harness, slots: 1, loops: 2);

        var auxiliary = await rig.Slots.AcquireAsync(CancellationToken.None);
        var id = await rig.CreateTaskAsync(repo);
        await Task.Delay(600);
        Assert.Equal(0, rig.Worker.Started);
        Assert.False((await rig.Tasks.GetAsync(id))!.IsTerminal);

        auxiliary.Dispose();
        Assert.True(await rig.TerminalAsync(id));
        Assert.Equal(1, rig.Worker.Started);
    }

    [Fact]
    public async Task An_interactive_task_runs_before_batch_tasks_that_were_already_waiting_for_a_slot()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        await using var rig = await Rig.CreateAsync(harness, slots: 1, loops: 3);

        var auxiliary = await rig.Slots.AcquireAsync(CancellationToken.None);
        var ids = new List<string>
        {
            await rig.EnqueueTaskAsync(repo, "batch one", TaskPriority.Batch),
            await rig.EnqueueTaskAsync(repo, "batch two", TaskPriority.Batch),
            await rig.EnqueueTaskAsync(repo, "batch three", TaskPriority.Batch),
        };
        await Task.Delay(600);
        ids.Add(await rig.EnqueueTaskAsync(repo, "interactive", TaskPriority.Interactive));

        auxiliary.Dispose();
        foreach (var id in ids)
            Assert.True(await rig.TerminalAsync(id));

        Assert.Contains("interactive", rig.Worker.Prompts.First());
    }

    [Fact]
    public async Task Without_slots_the_loops_run_in_parallel()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var harness = await CoreHarness.CreateAsync();
        await using var rig = await Rig.CreateAsync(harness, slots: 0, loops: 2, waitForPeer: true);

        var first = await rig.CreateTaskAsync(repo);
        var second = await rig.CreateTaskAsync(repo);

        Assert.True(await rig.TerminalAsync(first));
        Assert.True(await rig.TerminalAsync(second));
        Assert.Equal(2, rig.Worker.Peak);
    }
}
