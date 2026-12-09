using Capataz.Core.Orchestration;

namespace Capataz.Tests;

public class TaskQueuePriorityTests
{
    [Fact]
    public async Task Interactive_is_served_before_batch_and_each_level_is_fifo()
    {
        var queue = new TaskQueue();
        queue.Enqueue("b1");
        queue.Enqueue("b2", TaskPriority.Batch);
        queue.Enqueue("i1", TaskPriority.Interactive);
        queue.Enqueue("i2", TaskPriority.Interactive);

        using var cts = new CancellationTokenSource();
        var seen = new List<string>();
        await foreach (var id in queue.ReadAllAsync(cts.Token))
        {
            seen.Add(id);
            if (seen.Count == 4)
                cts.Cancel();
        }

        Assert.Equal(["i1", "i2", "b1", "b2"], seen);
    }

    [Fact]
    public async Task Reading_ends_when_cancelled_with_nothing_queued()
    {
        var queue = new TaskQueue();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await foreach (var _ in queue.ReadAllAsync(cts.Token))
            Assert.Fail("nothing was queued");
    }
}
