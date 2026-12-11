using Capataz.Core.Orchestration;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// A slot is counted as soon as it is granted, before the waiter resumes, so <see cref="ProcessSlots.InUse"/> tells
/// right away whether someone was let in.
/// </summary>
public class ProcessSlotsTests
{
    private static Task<IDisposable> Acquire(ProcessSlots slots) => slots.AcquireAsync(CancellationToken.None);

    private static Task<IDisposable> Granted(Task<IDisposable> pending) => pending.WaitAsync(TestTimeouts.Flow);

    [Fact]
    public async Task Raising_the_limit_releases_waiters_in_arrival_order()
    {
        var slots = new ProcessSlots(1);
        using var held = await Acquire(slots);
        var first = Acquire(slots);
        var second = Acquire(slots);
        var third = Acquire(slots);
        Assert.Equal(1, slots.InUse);

        slots.SetLimit(2);

        using var firstLease = await Granted(first);
        Assert.Equal(2, slots.Limit);
        Assert.Equal(2, slots.InUse);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);

        slots.SetLimit(4);

        using var secondLease = await Granted(second);
        using var thirdLease = await Granted(third);
        Assert.Equal(4, slots.InUse);
    }

    [Fact]
    public async Task Lowering_the_limit_keeps_active_leases_and_holds_new_ones_until_there_is_room()
    {
        var slots = new ProcessSlots(3);
        var a = await Acquire(slots);
        var b = await Acquire(slots);
        var c = await Acquire(slots);

        slots.SetLimit(1);

        Assert.Equal(1, slots.Limit);
        Assert.Equal(3, slots.InUse);
        var waiting = Acquire(slots);
        a.Dispose();
        b.Dispose();
        Assert.Equal(1, slots.InUse);
        Assert.False(waiting.IsCompleted);

        c.Dispose();

        using var lease = await Granted(waiting);
        Assert.Equal(1, slots.InUse);
    }

    [Fact]
    public async Task A_cancelled_waiter_leaves_the_queue()
    {
        var slots = new ProcessSlots(1);
        var held = await Acquire(slots);
        using var cts = new CancellationTokenSource();
        var cancelled = slots.AcquireAsync(cts.Token);
        var next = Acquire(slots);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Granted(cancelled));
        Assert.Equal(1, slots.InUse);
        held.Dispose();
        using var lease = await Granted(next);
        Assert.Equal(1, slots.InUse);
    }

    [Fact]
    public async Task An_already_cancelled_token_does_not_take_a_free_slot()
    {
        var slots = new ProcessSlots(1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slots.AcquireAsync(new CancellationToken(true)));

        Assert.Equal(0, slots.InUse);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Removing_the_limit_releases_every_waiter(int limit)
    {
        var slots = new ProcessSlots(1);
        using var held = await Acquire(slots);
        var waiting = new[] { Acquire(slots), Acquire(slots), Acquire(slots) };

        slots.SetLimit(limit);

        Assert.Equal(0, slots.Limit);
        var leases = await Task.WhenAll(waiting).WaitAsync(TestTimeouts.Flow);
        Assert.Equal(4, slots.InUse);
        foreach (var lease in leases)
            lease.Dispose();
        Assert.Equal(1, slots.InUse);
    }

    [Fact]
    public async Task In_use_counts_active_leases_and_a_second_dispose_releases_nothing()
    {
        var slots = new ProcessSlots(2);
        Assert.Equal(2, slots.Limit);
        Assert.Equal(0, slots.InUse);

        var a = await Acquire(slots);
        var b = await Acquire(slots);
        Assert.Equal(2, slots.InUse);

        a.Dispose();
        a.Dispose();
        Assert.Equal(1, slots.InUse);

        b.Dispose();
        Assert.Equal(0, slots.InUse);
    }

    [Fact]
    public async Task Leases_taken_without_a_limit_count_once_a_limit_is_set()
    {
        var slots = new ProcessSlots(0);
        var a = await Acquire(slots);
        var b = await Acquire(slots);
        Assert.Equal(2, slots.InUse);

        slots.SetLimit(1);
        var waiting = Acquire(slots);
        a.Dispose();
        Assert.Equal(1, slots.InUse);
        Assert.False(waiting.IsCompleted);

        b.Dispose();
        (await Granted(waiting)).Dispose();
        Assert.Equal(0, slots.InUse);
    }
}
