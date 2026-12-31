using Capataz.Core;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

internal sealed class BackupHostedService(DataBackup backup, IOptions<CapatazOptions> options,
    TimeProvider time, ILogger<BackupHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Backup.Enabled) return;
        await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), time);
        do
        {
            try
            {
                if (backup.CreateIfDue() is { } result)
                {
                    logger.LogInformation("Backup completed: {File}", result.File);
                    if (result.Skipped.Count > 0)
                        logger.LogWarning("Backup skipped {Count} files. See manifest.json", result.Skipped.Count);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("Scheduled backup failed ({Error})", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
