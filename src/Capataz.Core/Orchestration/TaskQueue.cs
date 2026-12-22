using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Orchestration;

public enum QueueCancelResult
{
    NotTracked,
    CancelledWhileQueued,
    CancellationRequested,
}

/// <summary>In-memory two-level FIFO of task ids (Interactive before Batch) with per-task cancellation.</summary>
public sealed class TaskQueue
{
    private const int Queued = 0, Running = 1, CancelledInQueue = 2;

    private readonly Queue<string> _interactive = new();
    private readonly Queue<string> _batch = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly ConcurrentDictionary<string, Slot> _slots = new();

    public void Enqueue(string taskId, TaskPriority priority = TaskPriority.Batch)
    {
        if (!_slots.TryAdd(taskId, new Slot()))
            throw new InvalidOperationException($"Task {taskId} is already queued.");
        lock (_gate)
            (priority == TaskPriority.Interactive ? _interactive : _batch).Enqueue(taskId);
        _available.Release();
    }

    public QueueCancelResult TryCancel(string taskId)
    {
        if (!_slots.TryGetValue(taskId, out var slot))
            return QueueCancelResult.NotTracked;
        var previous = Interlocked.CompareExchange(ref slot.State, CancelledInQueue, Queued);
        if (previous == Queued)
            return QueueCancelResult.CancelledWhileQueued;
        if (previous == Running)
            slot.Cts.Cancel();
        return QueueCancelResult.CancellationRequested;
    }

    /// <summary>Yields queued ids, always draining Interactive before Batch; ends when cancelled.</summary>
    public async IAsyncEnumerable<string> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await WaitForItemAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (TryDequeue() is { } next)
                yield return next;
        }
    }

    /// <summary>Claims one queued item without choosing which; follow with <see cref="TryDequeue"/>.</summary>
    internal Task WaitForItemAsync(CancellationToken ct) => _available.WaitAsync(ct);

    /// <summary>Takes the next id, Interactive before Batch, as of this call.</summary>
    internal string? TryDequeue()
    {
        lock (_gate)
            return _interactive.Count > 0 ? _interactive.Dequeue() : _batch.Count > 0 ? _batch.Dequeue() : null;
    }

    internal bool TryBeginRun(string taskId, out CancellationToken token)
    {
        token = default;
        if (!_slots.TryGetValue(taskId, out var slot))
            return false;
        if (Interlocked.CompareExchange(ref slot.State, Running, Queued) != Queued)
        {
            Complete(taskId);
            return false;
        }
        token = slot.Cts.Token;
        return true;
    }

    internal void Complete(string taskId)
    {
        if (_slots.TryRemove(taskId, out var slot))
            slot.Cts.Dispose();
    }

    private sealed class Slot
    {
        public int State = Queued;
        public readonly CancellationTokenSource Cts = new();
    }
}

/// <summary>
/// Consumes the queue with a bounded number of concurrent tasks. With <paramref name="slots"/>, each loop holds one slot
/// of the shared pool while its task runs, so tasks and auxiliary processes (repair, direct answer, critic) count together.
/// </summary>
public sealed class TaskRunner(
    TaskQueue queue,
    TaskOrchestrator orchestrator,
    int maxConcurrency,
    ILogger<TaskRunner> logger,
    ProcessSlots slots)
{
    public Task RunAsync(CancellationToken stoppingToken)
    {
        var loops = Enumerable.Range(0, Math.Max(1, maxConcurrency)).Select(_ => LoopAsync(stoppingToken));
        return Task.WhenAll(loops);
    }

    private static readonly TimeSpan WaitNotice = TimeSpan.FromSeconds(5);

    /// <summary>Acquires a slot; if that takes over 5 s, logs once that a task is waiting, and the total wait on acquiring.</summary>
    private async Task<IDisposable> AcquireWithNoticeAsync(CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var acquire = slots.AcquireAsync(ct);
        if (acquire.IsCompleted)
            return await acquire.ConfigureAwait(false);

        using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timer = Task.Delay(WaitNotice, timerCts.Token);
        var first = await Task.WhenAny(acquire, timer).ConfigureAwait(false);
        if (first == acquire)
        {
            timerCts.Cancel();
            return await acquire.ConfigureAwait(false);
        }

        logger.LogInformation(
            "A task is queued waiting for a free slot (limit {Limit}, in use {InUse})", slots.Limit, slots.InUse);
        var lease = await acquire.ConfigureAwait(false);
        logger.LogInformation("Queued task got a slot after waiting {WaitedSeconds:F1}s", started.Elapsed.TotalSeconds);
        return lease;
    }

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await queue.WaitForItemAsync(stoppingToken).ConfigureAwait(false);
                // The id is chosen only once a slot is held, so an Interactive task that arrives while the loops wait
                // still goes first. A waiting task is still queued and can be cancelled.
                using var lease = slots is null ? null : await AcquireWithNoticeAsync(stoppingToken).ConfigureAwait(false);
                // Items can still be claimed after a stop is requested: leave them unstarted, so their log stays queued.
                if (stoppingToken.IsCancellationRequested)
                    break;
                if (queue.TryDequeue() is not { } taskId || !queue.TryBeginRun(taskId, out var taskToken))
                    continue;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(taskToken, stoppingToken);
                    await orchestrator.RunAsync(taskId, linked.Token, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Task {TaskId} crashed the runner loop", taskId);
                }
                finally
                {
                    queue.Complete(taskId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
