using Capataz.Core.Events;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;

namespace Capataz.Core.Jobs;

public enum SteerStatus { Ok, EmptyText, JobNotFound, SubtaskNotFound, NotRunning }

/// <param name="Method">How the correction reaches the worker (<see cref="Workers.SteerMethods"/>); null unless Ok.</param>
public sealed record SteerResult(SteerStatus Status, string? SubtaskId = null, string? TaskId = null, string? Method = null, string? Detail = null);

/// <summary>
/// Sends a person's correction (<c>/corrigir</c>) to the worker of a running subtask without cancelling the job, and
/// records it (<c>subtask.steered</c>).
/// </summary>
public sealed class SubtaskSteerer(IEventStore store, WorkerSteeringRegistry registry, TimeProvider time)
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

    /// <summary>The running subtask scheduled last; null when none runs.</summary>
    public static SubtaskState? PickRunning(JobState job) =>
        job.Subtasks
            .Where(s => s.Status == SubtaskStatus.Running && s.TaskId is not null)
            .OrderByDescending(s => s.TaskId, StringComparer.Ordinal)
            .FirstOrDefault();
}
