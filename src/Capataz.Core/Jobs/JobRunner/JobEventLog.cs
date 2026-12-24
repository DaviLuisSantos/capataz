using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Telemetry;

namespace Capataz.Core.Jobs;

/// <summary>Writes the events of a job, and reads what they say about its subtasks.</summary>
internal sealed class JobEventLog(IEventStore store)
{
    // Job events are written even when the job is being cancelled.
    internal Task AppendAsync<T>(string jobId, string type, T payload)
    {
        CapatazTelemetry.Record(type, payload);
        return store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);
    }

    /// <summary>How many subtasks the last decision lets run at the same time, also for a resumed job; null without a decision.</summary>
    internal async Task<int?> MaxParallelAsync(string jobId) =>
        (await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false))
            .LastOrDefault(e => e.Type == JobEventTypes.SwarmDecided)?.GetPayload<SwarmDecided>().Workers;

    /// <summary>
    /// True when every subtask, including those kept by a resume, succeeded without changing any file. With
    /// <paramref name="only"/>, only those subtasks are looked at.
    /// </summary>
    internal async Task<bool> ChangedNothingAsync(string jobId, IReadOnlyCollection<string>? only = null)
    {
        var events = await store.ReadJobAsync(jobId, 0, CancellationToken.None).ConfigureAwait(false);
        var subtasks = JobProjection.Fold(events, DateTimeOffset.UtcNow).Subtasks
            .Where(s => only is null || only.Contains(s.Id))
            .ToList();
        return subtasks.Count > 0 && subtasks.All(s => s.NoChanges);
    }
}
