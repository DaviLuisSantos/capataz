using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Orchestration;

/// <summary>
/// Recalculates the limit of <see cref="ProcessSlots"/> from the free RAM while the instance runs, every
/// <see cref="CapatazOptions.ConcurrencyRecheckSeconds"/> with <see cref="CapatazOptions.AutoConcurrency"/> on.
/// </summary>
public sealed class ConcurrencyMonitor(
    ProcessSlots slots,
    IOptions<CapatazOptions> options,
    ILogger<ConcurrencyMonitor> logger,
    TimeProvider? time = null,
    Func<long?>? availableMemory = null) : BackgroundService
{
    /// <summary>Reads the free RAM, applies the limit it supports and returns it.</summary>
    public int Recheck()
    {
        var config = options.Value;
        var available = (availableMemory ?? ConcurrencyPlanner.AvailableMemoryBytes)();
        var inUse = slots.InUse;
        var old = slots.Limit;
        var limit = ConcurrencyPlanner.DecideRunning(
            config.MaxConcurrency, config.AutoConcurrency, available,
            config.ConcurrencyReserveMb, config.ConcurrencyPerWorkerMb, inUse);

        slots.SetLimit(limit);
        if (limit != old)
            logger.LogInformation(
                "Concurrency: {Old} -> {New} (free RAM {FreeMb} MB, in use {InUse})",
                old, limit, available / (1024 * 1024), inUse);
        return limit;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = options.Value;
        if (!config.AutoConcurrency || config.ConcurrencyRecheckSeconds <= 0)
            return;

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(config.ConcurrencyRecheckSeconds), time ?? TimeProvider.System);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                Recheck();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not recalculate the concurrency limit");
            }
        }
    }
}
