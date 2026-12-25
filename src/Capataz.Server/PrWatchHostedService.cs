using Capataz.Core;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>Runs the GitHub loop from time to time; does nothing while it is off.</summary>
internal sealed class PrWatchHostedService(
    PrWatcher watcher, IOptions<CapatazOptions> options, TimeProvider time, ILogger<PrWatchHostedService> logger)
    : BackgroundService
{
    private const int MinIntervalSeconds = 30;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.GitHubLoop;
        if (!settings.Enabled)
            return;

        // No pass at startup: the interrupted jobs are resumed first, so they are not taken for ended ones.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(MinIntervalSeconds, settings.PollIntervalSeconds)), time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var created = await watcher.SweepAsync(stoppingToken).ConfigureAwait(false);
                if (created > 0)
                    logger.LogInformation("The GitHub loop created {Count} jobs", created);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The GitHub loop failed");
            }
        }
    }
}
