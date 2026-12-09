using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Streaming;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// Subscribes to <see cref="TaskEventHub"/> and, when a job ends (completed or failed), consolidates what it taught into
/// the repo memory. Only runs with <c>Memory.Enabled</c>; a failure here never affects jobs.
/// </summary>
public sealed class RepoMemoryService(
    TaskEventHub hub,
    RepoMemoryConsolidator consolidator,
    IOptions<CapatazOptions> options,
    ILogger<RepoMemoryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var sub = hub.SubscribeAll();
        try
        {
            await foreach (var e in sub.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                await HandleAsync(e, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Consolidates the job of a terminal event; ignores everything else and never throws.</summary>
    public async Task HandleAsync(StreamEvent e, CancellationToken ct)
    {
        if (!options.Value.Memory.Enabled || !e.Durable || e.JobId is null)
            return;
        if (e.Type != JobEventTypes.JobCompleted && e.Type != JobEventTypes.JobFailed)
            return;

        try
        {
            await consolidator.ConsolidateAsync(e.JobId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Repo memory consolidation failed for job {JobId}", e.JobId);
        }
    }
}
