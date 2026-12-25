using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public enum SteerStatus { Ok, EmptyText, JobNotFound, SubtaskNotFound, NotRunning }

/// <param name="Method">How the correction reaches the worker (<see cref="Workers.SteerMethods"/>); null unless Ok.</param>
public sealed record SteerResult(SteerStatus Status, string? SubtaskId = null, string? TaskId = null, string? Method = null, string? Detail = null);

public enum RetryStatus { Ok, UnknownWorker, JobNotFound, SubtaskNotFound, NotRunning }

public sealed record RetryResult(RetryStatus Status, string? Detail = null);

/// <summary>
/// Sends a person's correction (<c>/corrigir</c>) to the worker of a running subtask without cancelling the job, and
/// records it (<c>subtask.steered</c>); or stops that worker to have the subtask run again (<c>subtask.retry.requested</c>).
/// </summary>
public sealed class SubtaskSteerer(
    IEventStore store, WorkerSteeringRegistry registry, SubtaskRetryRegistry retries, IWorkerCatalog catalog, TimeProvider time)
{
    /// <summary>Longest correction kept; the rest is cut.</summary>
    public const int MaxTextChars = 4000;

    /// <summary>
    /// Steers <paramref name="subtaskId"/>, or when it is null the running subtask scheduled last (task ids are
    /// time-ordered).
    /// </summary>
    public async Task<SteerResult> SteerAsync(string jobId, string? subtaskId, string? text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new SteerResult(SteerStatus.EmptyText);
        var correction = text.Trim();
        if (correction.Length > MaxTextChars)
            correction = correction[..MaxTextChars];

        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0)
            return new SteerResult(SteerStatus.JobNotFound, Detail: $"Job '{jobId}' not found.");
        var job = JobProjection.Fold(events, time.GetUtcNow());

        SubtaskState? subtask;
        if (string.IsNullOrWhiteSpace(subtaskId))
        {
            subtask = PickRunning(job);
            if (subtask is null)
                return new SteerResult(SteerStatus.NotRunning, Detail: $"Job '{jobId}' has no running subtask.");
        }
        else
        {
            subtask = job.Subtasks.FirstOrDefault(s => s.Id == subtaskId.Trim());
            if (subtask is null)
                return new SteerResult(SteerStatus.SubtaskNotFound, Detail: $"Job '{jobId}' has no subtask '{subtaskId}'.");
        }

        if (job.IsTerminal || subtask.Status != SubtaskStatus.Running || subtask.TaskId is not { } taskId)
            return new SteerResult(SteerStatus.NotRunning, subtask.Id,
                Detail: $"Subtask '{subtask.Id}' is not running ({subtask.Status.ToString().ToLowerInvariant()}).");

        if (registry.Steer(taskId, correction) is not { } method)
            return new SteerResult(SteerStatus.NotRunning, subtask.Id, taskId,
                Detail: $"The worker of subtask '{subtask.Id}' is not running any more.");

        await store.AppendAsync(jobId, JobEventTypes.SubtaskSteered, new SubtaskSteered(subtask.Id, taskId, correction, method),
            new EventScope(jobId, subtask.Id), CancellationToken.None).ConfigureAwait(false);
        return new SteerResult(SteerStatus.Ok, subtask.Id, taskId, method);
    }

    /// <summary>
    /// Tells the worker of a running subtask something, only if it takes it without starting again. Returns the method
    /// (<see cref="Workers.SteerMethods"/>), or null when it was not told. The caller records it.
    /// </summary>
    public async Task<string?> TellAsync(string jobId, string subtaskId, string text, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        var scheduled = events.LastOrDefault(e => e.Type == JobEventTypes.SubtaskScheduled && e.SubtaskId == subtaskId)
            ?.GetPayload<SubtaskScheduled>();
        return scheduled is null ? null : registry.SteerLive(scheduled.TaskId, text);
    }

    /// <summary>
    /// Stops the running attempt of <paramref name="subtaskId"/> and has the scheduler run it again as <paramref name="retry"/>
    /// says. Only a subtask that is running, in a job that is not a race; nothing is recorded when it is refused.
    /// </summary>
    public async Task<RetryResult> RetryAsync(string jobId, string subtaskId, SubtaskRetry retry, CancellationToken ct = default)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        if (events.Count == 0)
            return new RetryResult(RetryStatus.JobNotFound, $"Job '{jobId}' not found.");
        var job = JobProjection.Fold(events, time.GetUtcNow());
        var subtask = job.Subtasks.FirstOrDefault(s => s.Id == subtaskId.Trim());
        if (subtask is null)
            return new RetryResult(RetryStatus.SubtaskNotFound, $"Job '{jobId}' has no subtask '{subtaskId}'.");
        if (job.RaceSize is > 1)
            return new RetryResult(RetryStatus.NotRunning, $"Job '{jobId}' is a race: its subtasks run once each.");
        // A repair of the subtask also shows as running, but only an attempt of the scheduler can be stopped.
        if (job.IsTerminal || subtask.Status is not (SubtaskStatus.Running or SubtaskStatus.Verifying) || !retries.IsRunning(jobId, subtask.Id))
            return new RetryResult(RetryStatus.NotRunning,
                $"Subtask '{subtask.Id}' has no attempt running ({subtask.Status.ToString().ToLowerInvariant()}).");

        var asked = new SubtaskRetry(
            WorkerValues.Clean(retry.Worker), WorkerValues.Clean(retry.Model), WorkerValues.Clean(retry.Effort), retry.FromScratch);
        if (asked.Worker is { } name)
        {
            var (_, excluded) = await catalog.EligibleAsync([name], forceClaude: false, ct).ConfigureAwait(false);
            if (excluded.FirstOrDefault(x => WorkerExclusions.CannotRun(x.Reason)) is { } refused)
                return new RetryResult(RetryStatus.UnknownWorker, $"Worker '{name}' cannot run ({refused.Reason}).");
            asked = asked with { Worker = catalog.Named.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase))?.Name ?? name };
        }

        await store.AppendAsync(jobId, JobEventTypes.SubtaskRetryRequested,
            new SubtaskRetryRequested(subtask.Id, asked.Worker, asked.Model, asked.Effort, asked.FromScratch),
            new EventScope(jobId, subtask.Id), CancellationToken.None).ConfigureAwait(false);
        return retries.Request(jobId, subtask.Id, asked)
            ? new RetryResult(RetryStatus.Ok)
            : new RetryResult(RetryStatus.NotRunning, $"The attempt of subtask '{subtask.Id}' has just ended.");
    }

    /// <summary>The running subtask scheduled last; null when none runs.</summary>
    public static SubtaskState? PickRunning(JobState job) =>
        job.Subtasks
            .Where(s => s.Status == SubtaskStatus.Running && s.TaskId is not null)
            .OrderByDescending(s => s.TaskId, StringComparer.Ordinal)
            .FirstOrDefault();
}
