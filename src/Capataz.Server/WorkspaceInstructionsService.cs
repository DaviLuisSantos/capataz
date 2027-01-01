using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// Background service that triggers instructions refresh when jobs complete in a workspace.
/// Observes JobCompleted events, increments counter, and runs synthesizer when threshold + cooldown met.
/// </summary>
public sealed class WorkspaceInstructionsService(
    TaskEventHub hub,
    IEventStore eventStore,
    IWorkspaceStore workspaces,
    WorkspaceInstructionsSynthesizer synthesizer,
    TimeProvider time,
    IOptions<CapatazOptions> options,
    ILogger<WorkspaceInstructionsService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _synthesisLock = new(1, 1);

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

    /// <summary>Handles JobCompleted events; increments counter and triggers refresh if conditions met.</summary>
    public async Task HandleAsync(StreamEvent e, CancellationToken ct)
    {
        if (!e.Durable || e.JobId is null)
            return;
        if (e.Type != JobEventTypes.JobCompleted)
            return;

        try
        {
            // Get the JobCreated event to find WorkspaceId
            var events = await eventStore.ReadJobAsync(e.JobId, 0, ct).ConfigureAwait(false);
            var created = events.FirstOrDefault(ev => ev.Type == JobEventTypes.JobCreated);
            if (created is null)
                return;

            var jobCreated = created.GetPayload<JobCreated>();
            var workspaceId = jobCreated.WorkspaceId;
            if (string.IsNullOrWhiteSpace(workspaceId))
                return;

            // Increment completed jobs counter
            var detail = await workspaces.IncrementCompletedJobsAsync(workspaceId, ct).ConfigureAwait(false);
            if (detail is null)
                return;

            var ws = detail.Workspace;

            // The count stays: the first job after the pause refreshes them.
            if (ws.IsPaused(time.GetUtcNow()))
                return;

            // Check if we should trigger refresh
            if (!ShouldTriggerRefresh(ws, options.Value.Workspaces))
                return;

            // Protect synthesis with semaphore to respect rate limits
            await _synthesisLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await synthesizer.RefreshAsync(workspaceId, forceApply: false, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Instructions refresh failed for workspace {WorkspaceId}", workspaceId);
            }
            finally
            {
                _synthesisLock.Release();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "WorkspaceInstructionsService error handling event {EventId}", e.Id);
        }
    }

    private static bool ShouldTriggerRefresh(Workspace ws, WorkspaceOptions opts)
    {
        // Manual mode never triggers
        if (string.Equals(ws.InstructionsMode, WorkspaceInstructionsModes.Manual, StringComparison.OrdinalIgnoreCase))
            return false;

        // Check threshold
        if (ws.JobsSinceInstructionsUpdate < opts.InstructionsRefreshEveryJobs)
            return false;

        // Check cooldown
        var sinceUpdate = ws.InstructionsUpdatedAt ?? ws.PendingInstructionsAt;
        if (sinceUpdate.HasValue)
        {
            var hoursSince = (DateTimeOffset.UtcNow - sinceUpdate.Value).TotalHours;
            if (hoursSince < opts.InstructionsRefreshMinHours)
                return false;
        }

        // In suggest mode, also check if there's already a pending proposal
        if (string.Equals(ws.InstructionsMode, WorkspaceInstructionsModes.Suggest, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(ws.PendingInstructions))
                return false;
        }

        return true;
    }
}