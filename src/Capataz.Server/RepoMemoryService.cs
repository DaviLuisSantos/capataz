using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

/// <summary>
/// Subscribes to <see cref="TaskEventHub"/> and, when a job ends, consolidates what it taught into the repo memory,
/// collects the votes on the memories it was given and records its episode; a discarded job loses its memories. On start
/// it catches up on what ended while it was not listening. Only runs with <c>Memory.Enabled</c>; a failure here never
/// affects jobs.
/// </summary>
public sealed class RepoMemoryService(
    TaskEventHub hub,
    RepoMemoryConsolidator consolidator,
    MemoryFeedbackCollector feedback,
    IRepoMemoryStore memory,
    IEpisodeStore episodes,
    IEventStore store,
    ProjectGate gate,
    IOptions<CapatazOptions> options,
    TimeProvider time,
    ILogger<RepoMemoryService> logger) : BackgroundService
{
    /// <summary>Older jobs are not consolidated on start: that would spend synthesis on the whole history.</summary>
    private static readonly TimeSpan ConsolidationWindow = TimeSpan.FromDays(7);

    private static readonly string[] SweepTypes =
    [
        JobEventTypes.JobCompleted, JobEventTypes.JobFailed, JobEventTypes.JobCancelled, JobEventTypes.JobDiscarded,
        JobEventTypes.JobResumed, JobEventTypes.PlanApproved, JobEventTypes.MemoryConsolidated,
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Subscribed before the sweep: what ends meanwhile waits here.
        using var sub = hub.SubscribeAll();
        await Task.Yield(); // the sweep must not hold the startup of the server
        try
        {
            var reactivations = gate.Reactivations;
            await SweepAsync(stoppingToken).ConfigureAwait(false);
            await foreach (var e in sub.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                // What ended in a project while it was paused is consolidated now.
                if (gate.Reactivations is var now && now != reactivations)
                {
                    reactivations = now;
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
                }
                await HandleAsync(e, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Learns from the job of a terminal or discard event; ignores everything else and never throws.</summary>
    public async Task HandleAsync(StreamEvent e, CancellationToken ct)
    {
        if (!options.Value.Memory.Enabled || !e.Durable || e.JobId is not { } jobId)
            return;

        switch (e.Type)
        {
            case JobEventTypes.JobCompleted or JobEventTypes.JobFailed:
                await ConsolidateAsync(jobId, ct).ConfigureAwait(false);
                await StepAsync("feedback", jobId, () => feedback.CollectAsync(jobId, ct), ct).ConfigureAwait(false);
                await RecordEpisodeAsync(jobId, ct).ConfigureAwait(false);
                break;
            case JobEventTypes.JobCancelled:
                await RecordEpisodeAsync(jobId, ct).ConfigureAwait(false);
                break;
            case JobEventTypes.JobDiscarded:
                await StepAsync("rejection", jobId, () => memory.RejectBySourceJobAsync(jobId, ct), ct).ConfigureAwait(false);
                await RecordEpisodeAsync(jobId, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Records the episode of every finished job that has none, then consolidates the recently finished ones that were
    /// not; never throws, except when cancelled.
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        if (!options.Value.Memory.Enabled)
            return;

        try
        {
            var events = await store.ReadByTypesAsync(SweepTypes, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct)
                .ConfigureAwait(false);
            var known = await episodes.KnownJobIdsAsync(ct).ConfigureAwait(false);
            var since = time.GetUtcNow() - ConsolidationWindow;

            var missing = new List<string>();
            var pending = new List<string>();
            foreach (var job in events.GroupBy(e => e.JobId ?? e.TaskId))
            {
                TaskEvent? end = null;
                var consolidated = false;
                var discarded = false;
                foreach (var e in job)
                {
                    switch (e.Type)
                    {
                        case JobEventTypes.JobCompleted or JobEventTypes.JobFailed or JobEventTypes.JobCancelled:
                            end = e;
                            consolidated = false;
                            break;
                        case JobEventTypes.JobResumed or JobEventTypes.PlanApproved:
                            end = null;
                            break;
                        case JobEventTypes.MemoryConsolidated:
                            consolidated = true;
                            break;
                        case JobEventTypes.JobDiscarded:
                            discarded = true;
                            break;
                    }
                }

                if (end is null && !discarded)
                    continue;
                if (!known.Contains(job.Key))
                    missing.Add(job.Key);
                if (!discarded && !consolidated && end is { Type: not JobEventTypes.JobCancelled } && end.OccurredAt >= since)
                    pending.Add(job.Key);
            }

            // Episodes first: they are cheap, and a consolidation may wait on a model.
            foreach (var jobId in missing)
                await RecordEpisodeAsync(jobId, ct).ConfigureAwait(false);
            foreach (var jobId in pending)
                await ConsolidateAsync(jobId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Repo memory sweep failed");
        }
    }

    private Task ConsolidateAsync(string jobId, CancellationToken ct) =>
        StepAsync("consolidation", jobId, async () =>
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            var workspaceId = events.FirstOrDefault(e => e.Type == JobEventTypes.JobCreated)?.GetPayload<JobCreated>().WorkspaceId;
            if (!await gate.IsPausedAsync(workspaceId, ct).ConfigureAwait(false))
                await consolidator.ConsolidateAsync(jobId, ct).ConfigureAwait(false);
        }, ct);

    private Task RecordEpisodeAsync(string jobId, CancellationToken ct) =>
        StepAsync("episode", jobId, async () =>
        {
            var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
            if (JobEpisodeBuilder.Build(events) is { } episode)
                await episodes.UpsertAsync(episode, ct).ConfigureAwait(false);
        }, ct);

    // Each step fails on its own, so that one does not cost the job the others.
    private async Task StepAsync(string step, string jobId, Func<Task> action, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Repo memory {Step} failed for job {JobId}", step, jobId);
        }
    }
}
