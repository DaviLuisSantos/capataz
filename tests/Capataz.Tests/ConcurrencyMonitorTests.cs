using Capataz.Core;
using Capataz.Core.Orchestration;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ConcurrencyMonitorTests
{
    private const long ReserveMb = 2048;
    private const long PerWorkerMb = 1536;

    private long? _available;
    private readonly RecordingLogger _logger = new();

    /// <summary>Free RAM, in bytes, that fits exactly this many new workers.</summary>
    private static long RoomFor(int workers) => (ReserveMb + workers * PerWorkerMb) * 1024 * 1024;

    private ConcurrencyMonitor Monitor(ProcessSlots slots, bool auto = true) => Build.ConcurrencyMonitor(
        slots,
        Options.Create(new CapatazOptions
        {
            MaxConcurrency = 6,
            AutoConcurrency = auto,
            ConcurrencyReserveMb = ReserveMb,
            ConcurrencyPerWorkerMb = PerWorkerMb,
        }),
        _logger,
        availableMemory: () => _available);

    [Fact]
    public async Task Raises_the_limit_when_the_ram_comes_back()
    {
        var slots = new ProcessSlots(1);
        var monitor = Monitor(slots);
        using var held = await slots.AcquireAsync(CancellationToken.None);
        var waiting = slots.AcquireAsync(CancellationToken.None);
        _available = RoomFor(3);

        // 3 new workers fit, plus the one already running.
        Assert.Equal(4, monitor.Recheck());

        Assert.Equal(4, slots.Limit);
        using var lease = await waiting.WaitAsync(TestTimeouts.Flow);
    }

    [Fact]
    public async Task Lowers_the_limit_when_ram_is_short_without_revoking_active_leases()
    {
        var slots = new ProcessSlots(6);
        var monitor = Monitor(slots);
        var leases = new List<IDisposable>();
        for (var i = 0; i < 3; i++)
            leases.Add(await slots.AcquireAsync(CancellationToken.None));
        _available = 0;

        // The 3 active workers' RAM counts as available (covers the reserve), so the floor of 2 applies.
        Assert.Equal(2, monitor.Recheck());

        Assert.Equal(2, slots.Limit);
        Assert.Equal(3, slots.InUse);
        var waiting = slots.AcquireAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        foreach (var lease in leases)
            lease.Dispose();
        (await waiting.WaitAsync(TestTimeouts.Flow)).Dispose();
    }

    [Fact]
    public void Logs_only_when_the_limit_changes()
    {
        var slots = new ProcessSlots(6);
        var monitor = Monitor(slots);

        _available = RoomFor(6);
        monitor.Recheck();
        Assert.Empty(_logger.Messages);

        _available = RoomFor(2);
        monitor.Recheck();
        monitor.Recheck();

        var message = Assert.Single(_logger.Messages);
        Assert.Equal($"Concurrency: 6 -> 2 (free RAM {ReserveMb + 2 * PerWorkerMb} MB, in use 0)", message);
    }

    [Fact]
    public void Keeps_the_configured_maximum_with_auto_concurrency_off()
    {
        var slots = new ProcessSlots(6);
        var monitor = Monitor(slots, auto: false);
        _available = 0;

        Assert.Equal(6, monitor.Recheck());

        Assert.Equal(6, slots.Limit);
        Assert.Empty(_logger.Messages);
    }

    private sealed class RecordingLogger : ILogger<ConcurrencyMonitor>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
