using Capataz.Core.Budget;

namespace Capataz.Tests;

public class LazyReadingTests
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static TaskCompletionSource<string> Source() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Peek_FirstCallReturnsNullAndStartsOneRead()
    {
        var calls = 0;
        var pending = Source();
        var reading = new LazyReading<string>(new ManualTime(), CacheFor, _ =>
        {
            Interlocked.Increment(ref calls);
            return pending.Task;
        });

        Assert.Null(reading.Peek());
        Assert.Null(reading.Peek());

        var get = reading.GetAsync(CancellationToken.None);
        pending.SetResult("a");

        Assert.Equal("a", await get.WaitAsync(Patience));
        Assert.Equal("a", reading.Peek());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Peek_ReturnsTheExpiredValueAndRefreshesInTheBackground()
    {
        var time = new ManualTime();
        var next = Source();
        next.SetResult("a");
        var reading = new LazyReading<string>(time, CacheFor, _ => next.Task);
        Assert.Equal("a", await reading.GetAsync(CancellationToken.None).WaitAsync(Patience));

        next = Source();
        time.Advance(CacheFor);

        Assert.Equal("a", reading.Peek());
        var refresh = reading.GetAsync(CancellationToken.None);
        Assert.False(refresh.IsCompleted);

        next.SetResult("b");
        Assert.Equal("b", await refresh.WaitAsync(Patience));
        Assert.Equal("b", reading.Peek());
    }

    [Fact]
    public async Task Exception_KeepsTheLastValue()
    {
        var time = new ManualTime();
        var fail = false;
        var reading = new LazyReading<string>(time, CacheFor,
            _ => fail ? Task.FromException<string>(new InvalidOperationException()) : Task.FromResult("a"));
        Assert.Equal("a", await reading.GetAsync(CancellationToken.None).WaitAsync(Patience));

        fail = true;
        time.Advance(CacheFor);

        Assert.Equal("a", await reading.GetAsync(CancellationToken.None).WaitAsync(Patience));
        Assert.Equal("a", reading.Peek());
    }

    [Fact]
    public async Task GetAsync_ConcurrentCallsShareOneRead()
    {
        var calls = 0;
        var pending = Source();
        var reading = new LazyReading<string>(new ManualTime(), CacheFor, _ =>
        {
            Interlocked.Increment(ref calls);
            return pending.Task;
        });

        var gets = Enumerable.Range(0, 8).Select(_ => reading.GetAsync(CancellationToken.None)).ToArray();
        pending.SetResult("a");

        Assert.All(await Task.WhenAll(gets).WaitAsync(Patience), value => Assert.Equal("a", value));
        Assert.Equal(1, calls);
    }
}
