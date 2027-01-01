using Capataz.Core.Api;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;

namespace Capataz.Server;

/// <summary>
/// The jobs the list endpoint serves, kept in memory: the events of every job are read once (on the first listing) and
/// from then on only the durable events published on <see cref="TaskEventHub.SubscribeAll"/> are added, so listing
/// does not read the streams again. Only the page asked for is folded, and a finished job's summary is kept until a new
/// event of it arrives.
/// </summary>
public sealed class JobSummaryCache : IDisposable
{
    private sealed class Entry
    {
        /// <summary>The events of the job; after <see cref="Released"/> only the ones that arrived since.</summary>
        public List<TaskEvent> Events { get; set; } = [];
        /// <summary>The summary of a finished job is kept and its events were let go; a new event brings the stream back.</summary>
        public bool Released { get; set; }
        public long LastId { get; set; }
        public string? RepoKey { get; set; }
        public bool HasCreated { get; set; }
        public JobSummary? Summary { get; set; }
        public long SummaryAtId { get; set; }
    }

    private readonly IEventStore _store;
    private readonly TimeProvider _time;
    private readonly TaskEventHub.Subscription _subscription;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private volatile bool _loaded;

    public JobSummaryCache(
        IEventStore store,
        TaskEventHub hub,
        TimeProvider time)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
        // Subscribed before anything is read, so no event falls between the first read and the stream.
        _subscription = hub.SubscribeAll();
        _ = Task.Run(PumpAsync);
    }

    /// <summary>Newest jobs first (job ids are time-ordered UUIDv7); <paramref name="repo"/> filters before anything is folded.</summary>
    public async Task<IReadOnlyList<JobSummary>> ListAsync(int limit, string? repo, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        var wanted = string.IsNullOrWhiteSpace(repo) ? null : JobEndpoints.NormalizePath(repo);
        var now = _time.GetUtcNow();

        var picked = new List<(string Id, Entry Entry, JobSummary? Kept, TaskEvent[]? Events, long LastId)>();
        lock (_gate)
        {
            Drain();
            foreach (var id in _jobs.Keys.OrderByDescending(i => i, StringComparer.Ordinal))
            {
                if (picked.Count >= limit)
                    break;
                var entry = _jobs[id];
                if (wanted is not null && entry.RepoKey != wanted)
                    continue;
                if (entry.Summary is { IsTerminal: true } kept && entry.SummaryAtId == entry.LastId)
                {
                    picked.Add((id, entry, kept, null, entry.LastId));
                    continue;
                }
                if (entry.Released)
                {
                    // A finished job got a new event: its stream is read again, outside the lock.
                    picked.Add((id, entry, null, null, entry.LastId));
                    continue;
                }
                if (entry.Events.Count == 0 || entry.Events[0].Type is not (JobEventTypes.JobCreated or JobEventTypes.JobAccepted))
                    continue;
                // A copy: the list of an entry grows under the lock, and the fold below runs outside it.
                picked.Add((id, entry, null, entry.Events.ToArray(), entry.LastId));
            }
        }

        var list = new List<JobSummary>(picked.Count);
        foreach (var (id, entry, kept, snapshot, pickedId) in picked)
        {
            if (kept is not null)
            {
                list.Add(kept);
                continue;
            }

            var events = snapshot;
            var lastId = pickedId;
            if (events is null)
            {
                var read = await _store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
                if (read.Count == 0)
                    continue;
                lock (_gate)
                {
                    // What arrived while the stream was being read is already in the entry: keep what is after what was read.
                    var lastRead = read[^1].Id;
                    var merged = new List<TaskEvent>(read);
                    merged.AddRange(entry.Events.Where(e => e.Id > lastRead));
                    entry.Events = merged;
                    entry.Released = false;
                    lastId = entry.LastId;
                    events = merged.ToArray();
                }
            }

            JobSummary summary;
            try
            {
                summary = ToSummary(JobProjection.Fold(events, now));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // A job whose log does not fold is left out of the list instead of breaking it.
                continue;
            }
            lock (_gate)
            {
                entry.Summary = summary;
                entry.SummaryAtId = lastId;
                if (summary.IsTerminal && entry.LastId == lastId)
                {
                    // Nothing more is expected of a finished job: the events go, the summary and the last id stay.
                    entry.Events = [];
                    entry.Released = true;
                }
            }
            list.Add(summary);
        }
        return list.OrderByDescending(j => j.CreatedAt).ToList();
    }

    public static JobSummary ToSummary(JobState s) =>
        new(s.Id, s.Status, s.RepoPath, s.Prompt, s.EstimatedCostUsd, s.DurationMs, s.CreatedAt, s.IsTerminal,
            s.Reason, s.FailureKind, s.SkipPlan, s.Unverified, s.EscalatedTo,
            s.ContinuesFrom, s.IntegrationBranch, s.Question, s.Warning, s.Decision, s.NoChanges,
            s.Partial, s.ContextCut, s.Behind, s.Merged, s.Discarded, s.WorkspaceId, s.Chat,
            s.WaitingApproval, s.Kind, s.Artifacts.Select(a => a.Name).Distinct().Count(),
            s.WaitingInput,
            s.Deferred,
            s.Paired is not null,
            s.Paused,
            s.TeamProfile?.Name,
            s.WaitsFor,
            s.VersionOf);

    public void Dispose()
    {
        // The token source is not disposed: the pump may still read its token while it ends.
        _stop.Cancel();
        _subscription.Dispose();
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded)
            return;
        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded)
                return;
            foreach (var id in await _store.ListJobIdsAsync(ct).ConfigureAwait(false))
            {
                var events = await _store.ReadJobAsync(id, 0, ct).ConfigureAwait(false);
                if (events.Count == 0)
                    continue;
                lock (_gate)
                {
                    // Events published while this was being read were added already: keep the ones after what was read.
                    var lastRead = events[^1].Id;
                    var merged = new List<TaskEvent>(events);
                    if (_jobs.TryGetValue(id, out var live))
                        merged.AddRange(live.Events.Where(e => e.Id > lastRead));
                    _jobs[id] = Build(merged);
                }
            }
            _loaded = true;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await _subscription.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                lock (_gate)
                    Drain();
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
    }

    /// <summary>Applies what is waiting on the stream; the caller holds the lock.</summary>
    private void Drain()
    {
        while (_subscription.Reader.TryRead(out var e))
        {
            if (!e.Durable || e.JobId is null || e.Id is not { } id || e.Seq is not { } seq)
                continue;
            Apply(new TaskEvent(id, e.TaskId, seq, e.Type, e.OccurredAt, e.Data, e.JobId, e.SubtaskId));
        }
    }

    private void Apply(TaskEvent e)
    {
        if (!_jobs.TryGetValue(e.JobId!, out var entry))
            _jobs[e.JobId!] = entry = new Entry();
        if (e.Id <= entry.LastId)
            return;
        // A listing folds a copy it took under the lock, so the list can simply grow. After a release it holds only the
        // events since, which tells the listing that the stream has to be read again.
        entry.Events.Add(e);
        entry.LastId = e.Id;
        Track(entry, e);
    }

    private static Entry Build(List<TaskEvent> events)
    {
        var entry = new Entry { Events = events, LastId = events.Count > 0 ? events.Max(e => e.Id) : 0 };
        foreach (var e in events)
            Track(entry, e);
        return entry;
    }

    /// <summary>The repository of a job, from its request and then from job.created, which replaces it.</summary>
    private static void Track(Entry entry, TaskEvent e)
    {
        try
        {
            if (e.Type == JobEventTypes.JobCreated)
            {
                entry.RepoKey = JobEndpoints.NormalizePath(e.GetPayload<JobCreated>().RepoPath);
                entry.HasCreated = true;
            }
            else if (e.Type == JobEventTypes.JobAccepted && !entry.HasCreated)
            {
                entry.RepoKey = JobEndpoints.NormalizePath(e.GetPayload<JobAccepted>().Request.RepoPath ?? "");
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // A payload that does not read leaves the job without a repository to filter by.
        }
    }
}
