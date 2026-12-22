using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>
/// How often each worker's recent tasks succeeded, read from the event log. A run counts as a success when the task was
/// approved; as a failure when it was rejected, belongs to a job whose first test failed, or the worker itself failed
/// (timeout, step limit, loop, denied permission, error exit, error while running, nothing delivered). Anything else
/// (cancelled, interrupted, internal errors, merge conflicts, a change that needed no change, work delivered only in
/// part) says nothing about the worker and is left out.
/// <see cref="HistorySignal"/> counts are weighted by age (<see cref="RouterOptions.HalfLifeDays"/>) and read only the
/// last <see cref="RouterOptions.HistoryDays"/> days.
/// </summary>
public sealed class WorkerHistory(IEventStore store, IOptions<CapatazOptions> options, TimeProvider time, ILogger<WorkerHistory> logger)
    : IWorkerHistory, IArmStatsSource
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

    private sealed record Run(string RepoKey, string Worker, string? Model, string? Effort, bool Question, bool Succeeded, long? DurationMs,
        decimal? CostUsd, DateTimeOffset At, string Prompt);

    private sealed record Snapshot(DateTimeOffset At, IReadOnlyList<Run> Runs);

    // Replaced as a whole; concurrent callers may at worst read the log twice.
    private volatile Snapshot? _cache;

    private readonly object _refreshGate = new();
    private Task _refresh = Task.CompletedTask;

    /// <summary>The renewal running in the background; already completed when none is.</summary>
    public Task PendingRefresh
    {
        get { lock (_refreshGate) return _refresh; }
    }

    public async Task<IReadOnlyList<HistorySignal>> GetAsync(string repoPath, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var from = now.AddDays(-options.Value.Router.HistoryDays);
        var runs = (await RunsAsync(ct).ConfigureAwait(false)).Where(r => r.At >= from).ToList();
        var repo = ArmStatistics.RepoKey(repoPath);
        return
        [
            .. Summarize(runs.Where(r => r.RepoKey == repo), thisRepo: true, now),
            // Throwaway repositories (bench, e2e) count only for themselves.
            .. Summarize(runs.Where(r => r.RepoKey == repo || !ArmStatistics.IsTempRepo(r.RepoKey)), thisRepo: false, now),
        ];
    }

    public async Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct)
    {
        var runs = await RunsAsync(ct).ConfigureAwait(false);
        return
        [
            .. runs.Where(r => r.At >= since).Select(r => new ArmObservation(
                ArmIds.Of(r.Worker, r.Model), r.Worker, r.Model, r.Question ? "question" : "change", r.RepoKey,
                r.Succeeded, r.CostUsd, r.DurationMs ?? 0, r.At, r.Prompt, r.Effort)),
        ];
    }

    private IEnumerable<HistorySignal> Summarize(IEnumerable<Run> runs, bool thisRepo, DateTimeOffset now)
    {
        var minimum = Math.Max(1, options.Value.Router.HistoryMinRuns);
        var halfLife = options.Value.Router.HalfLifeDays;
        foreach (var g in runs.GroupBy(r => (r.Worker, r.Question))
                     .OrderBy(g => g.Key.Worker, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.Question))
        {
            double total = 0, succeeded = 0;
            foreach (var run in g)
            {
                var weight = ArmStatistics.Decay(now - run.At, halfLife);
                total += weight;
                if (run.Succeeded)
                    succeeded += weight;
            }

            var count = Round(total);
            if (count < minimum)
                continue;
            var (low, high) = ArmStatistics.Wilson(succeeded, total);
            yield return new HistorySignal(g.Key.Worker, g.Key.Question, thisRepo, count, Round(succeeded),
                Median(g.Select(r => r.DurationMs).OfType<long>()), low, high);
        }
    }

    private static int Round(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    private async Task<IReadOnlyList<Run>> RunsAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var cached = _cache;
        if (cached is not null && now - cached.At < CacheLifetime)
            return cached.Runs;

        // An old value is answered at once while one background read renews it; only without any value is the read awaited.
        if (cached is not null)
        {
            StartRefresh();
            return cached.Runs;
        }

        return await LoadAsync(now, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<Run>> LoadAsync(DateTimeOffset now, CancellationToken ct)
    {
        // A task may have started before the window it finished in, so everything is read and the end is what counts.
        var events = await store.ReadByTypesAsync(EventTypesRead, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        var runs = Collect(events);
        _cache = new Snapshot(now, runs);
        return runs;
    }

    private void StartRefresh()
    {
        lock (_refreshGate)
        {
            if (!_refresh.IsCompleted)
                return;
            _refresh = Task.Run(RefreshAsync);
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            await LoadAsync(time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The previous value stays; the next call after the lifetime tries again.
            logger.LogWarning(ex, "Could not renew the worker history; keeping the previous one");
        }
    }

    private static List<Run> Collect(IReadOnlyList<TaskEvent> events)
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
            if (end is null)
                continue;
            if (task.FirstOrDefault(e => e.Type == EventTypes.TaskCreated)?.GetPayload<TaskCreated>() is not { } created)
                continue;

            var question = WorkerPrompts.IsReadOnly(created.Prompt);
            var jobFailed = end.JobId is not null && failedJobs.Contains(end.JobId);
            var started = task.LastOrDefault(e => e.Type == EventTypes.WorkerStarted);
            var finished = task.LastOrDefault(e => e.Type == EventTypes.WorkerFinished);
            // Started and never finished: the run itself threw.
            var threw = started is not null && (finished is null || finished.Seq < started.Seq);
            if (Outcome(end, jobFailed, threw) is not { } succeeded)
                continue;

            var ran = started?.GetPayload<WorkerStarted>();
            var worker = ran?.Worker ?? created.Worker;
            // The model and effort the run reported; in older logs, the task's, which belong to the worker it was created for.
            var sameWorker = string.Equals(worker, created.Worker, StringComparison.OrdinalIgnoreCase);
            var model = ran?.Model ?? (sameWorker ? created.Model : null);
            var effort = ran?.Effort ?? (sameWorker ? created.Effort : null);
            var result = threw ? null : task.Where(e => e.Type == EventTypes.WorkerFinished)
                .Aggregate((WorkerFinished?)null, (sum, e) => WorkerFinished.Accumulate(sum, e.GetPayload<WorkerFinished>()));
            runs.Add(new Run(ArmStatistics.RepoKey(created.RepoPath), worker, model, effort, question, succeeded,
                result?.DurationMs, result?.EstimatedCostUsd, end.OccurredAt, created.Prompt));
        }
        return runs;
    }

    /// <summary>True for a success, false for a failure, null for a run that is not counted.</summary>
    private static bool? Outcome(TaskEvent end, bool jobTestFailed, bool threw)
    {
        switch (end.Type)
        {
            case EventTypes.TaskCompleted:
                var completed = end.GetPayload<TaskCompleted>();
                return completed.NoChanges || completed.Partial is not null ? null : completed.Approved && !jobTestFailed;
            case EventTypes.TaskFailed:
                return IsWorkerFailure(end.GetPayload<TaskFailed>().Reason, threw) ? false : null;
            default:
                return null;
        }
    }

    // The reasons written by the server for a worker that ran and did not deliver. Only the start is matched: what
    // follows may quote the worker, which may say anything.
    private static bool IsWorkerFailure(string reason, bool threw) =>
        Starts(reason, "Worker timed out")
        || Starts(reason, "Worker exited with code ")
        || Starts(reason, "Worker finished without ")
        || Starts(reason, WorkerFailures.MaxSteps)
        || Starts(reason, WorkerFailures.Stuck)
        || Starts(reason, WorkerFailures.Denied)
        || (threw && Starts(reason, "Unexpected error:"));

    private static bool Starts(string reason, string prefix) => reason.StartsWith(prefix, StringComparison.Ordinal);

    private static long Median(IEnumerable<long> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return 0;
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
