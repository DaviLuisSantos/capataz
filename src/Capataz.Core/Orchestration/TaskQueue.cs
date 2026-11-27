using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Capataz.Core.Orchestration;

public enum QueueCancelResult
{
    NotTracked,
    CancelledWhileQueued,
    CancellationRequested,
}

/// <summary>In-memory FIFO of task ids with per-task cancellation.</summary>
public sealed class TaskQueue
{
    private const int Queued = 0, Running = 1, CancelledInQueue = 2;

    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, Slot> _slots = new();

    public void Enqueue(string taskId)
    {
        if (!_slots.TryAdd(taskId, new Slot()))
            throw new InvalidOperationException($"Task {taskId} is already queued.");
        _channel.Writer.TryWrite(taskId);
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

    internal ChannelReader<string> Reader => _channel.Reader;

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

/// <summary>Consumes the queue with a bounded number of concurrent tasks.</summary>
public sealed class TaskRunner(TaskQueue queue, TaskOrchestrator orchestrator, int maxConcurrency, ILogger<TaskRunner> logger)
{
    public Task RunAsync(CancellationToken stoppingToken)
    {
        var loops = Enumerable.Range(0, Math.Max(1, maxConcurrency)).Select(_ => LoopAsync(stoppingToken));
        return Task.WhenAll(loops);
    }

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var taskId in queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                // Buffered ids are still read after a stop is requested: leave them unstarted, so their log stays queued.
                if (stoppingToken.IsCancellationRequested)
                    break;
                if (!queue.TryBeginRun(taskId, out var taskToken))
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
