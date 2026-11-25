using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>
/// How often each worker's recent tasks succeeded, read from the event log. A run counts as a success when the task was
/// approved; as a failure when it was rejected, timed out, hit the step limit, changed nothing, or belongs to a job
/// whose first test failed. Anything else (cancelled, interrupted, internal errors, merge conflicts, a change that
/// needed no change, work delivered only in part) says nothing about the worker and is left out.
/// </summary>
public sealed class WorkerHistory(IEventStore store, IOptions<CapatazOptions> options, TimeProvider time) : IWorkerHistory
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(1);

    private static readonly string[] EventTypesRead =
    [
        EventTypes.TaskCreated,
        EventTypes.WorkerStarted,
        EventTypes.WorkerFinished,
        EventTypes.TaskCompleted,
        EventTypes.TaskFailed,
        EventTypes.TaskCancelled,
        JobEventTypes.JobVerifyFinished,
    ];

    private sealed record Run(string RepoKey, string Worker, bool Question, bool Succeeded, long? DurationMs);

    private sealed record Snapshot(DateTimeOffset At, IReadOnlyList<Run> Runs);

    // Replaced as a whole; concurrent callers may at worst read the log twice.
    private volatile Snapshot? _cache;

    public async Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct)
    {
        var runs = await RunsAsync(ct).ConfigureAwait(false);
        var repo = RepoKey(repoPath);
        return
        [
            .. Summarize(runs.Where(r => r.RepoKey == repo), thisRepo: true),
            .. Summarize(runs, thisRepo: false),
        ];
    }

    private IEnumerable<HistorySignal> Summarize(IEnumerable<Run> runs, bool thisRepo) =>
        runs.GroupBy(r => (r.Worker, r.Question))
            .Where(g => g.Count() >= options.Value.Router.HistoryMinRuns)
            .OrderBy(g => g.Key.Worker, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Question)
            .Select(g => new HistorySignal(g.Key.Worker, g.Key.Question, thisRepo, g.Count(), g.Count(r => r.Succeeded),
                Median(g.Select(r => r.DurationMs).OfType<long>())));

    private async Task<IReadOnlyList<Run>> RunsAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_cache is { } cached && now - cached.At < CacheLifetime)
            return cached.Runs;

        // A task may have started before the window it finished in, so everything is read and the end is what counts.
        var events = await store.ReadByTypesAsync(EventTypesRead, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var runs = Collect(events, now.AddDays(-options.Value.Router.HistoryDays));
        _cache = new Snapshot(now, runs);
        return runs;
    }

    private static List<Run> Collect(IReadOnlyList<TaskEvent> events, DateTimeOffset from)
    {
        // Events come in global id order, so the first verification of a job is the first one seen.
        var failedJobs = events
            .Where(e => e.Type == JobEventTypes.JobVerifyFinished)
            .GroupBy(e => e.JobId ?? e.TaskId)
            .Where(g => !g.First().GetPayload<JobVerifyFinished>().Passed)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        // With more than one subtask a failed job test cannot be blamed on any of their workers.
        failedJobs.ExceptWith(events
            .Where(e => e.JobId is not null && e.SubtaskId is not null)
            .GroupBy(e => e.JobId!)
            .Where(g => g.Select(e => e.SubtaskId).Distinct().Count() > 1)
            .Select(g => g.Key));

        var runs = new List<Run>();
        foreach (var task in events.Where(e => e.Type != JobEventTypes.JobVerifyFinished).GroupBy(e => e.TaskId))
        {
            var end = task.LastOrDefault(e => EventTypes.IsTerminal(e.Type));
            if (end is null || end.OccurredAt < from)
                continue;
            if (task.FirstOrDefault(e => e.Type == EventTypes.TaskCreated)?.GetPayload<TaskCreated>() is not { } created)
                continue;

            var question = WorkerPrompts.IsReadOnly(created.Prompt);
            var jobFailed = end.JobId is not null && failedJobs.Contains(end.JobId);
            if (Outcome(end, question, jobFailed) is not { } succeeded)
                continue;

            var worker = task.LastOrDefault(e => e.Type == EventTypes.WorkerStarted)?.GetPayload<WorkerStarted>().Worker
                ?? created.Worker;
            var duration = task.LastOrDefault(e => e.Type == EventTypes.WorkerFinished)?.GetPayload<WorkerFinished>().DurationMs;
            runs.Add(new Run(RepoKey(created.RepoPath), worker, question, succeeded, duration));
        }
        return runs;
    }

    /// <summary>True for a success, false for a failure, null for a run that is not counted.</summary>
    private static bool? Outcome(TaskEvent end, bool question, bool jobTestFailed)
    {
        switch (end.Type)
        {
            case EventTypes.TaskCompleted:
                var completed = end.GetPayload<TaskCompleted>();
                return completed.NoChanges || completed.Partial is not null ? null : completed.Approved && !jobTestFailed;
            case EventTypes.TaskFailed:
                return IsWorkerFailure(end.GetPayload<TaskFailed>().Reason, question) ? false : null;
            default:
                return null;
        }
    }

    // The reasons written by the task orchestrator for a worker that ran and did not deliver.
    private static bool IsWorkerFailure(string reason, bool question) =>
        reason.StartsWith("Worker timed out", StringComparison.Ordinal)
        || reason.StartsWith(WorkerFailures.MaxSteps, StringComparison.Ordinal)
        // A question's failure quotes the worker's answer, which may say anything.
        || (!question
            && reason.StartsWith("Worker ", StringComparison.Ordinal)
            && reason.Contains("without changing any file", StringComparison.Ordinal));

    private static string RepoKey(string path) => path.Replace('\\', '/').TrimEnd('/').ToUpperInvariant();

    private static long Median(IEnumerable<long> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return 0;
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
