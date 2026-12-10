using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Stats;

/// <summary>How many change jobs of a repository Capataz approved recently (the "known project" plan-skip signal).</summary>
public interface IApprovedJobs
{
    Task<int> CountAsync(string repoPath, CancellationToken ct);
}

/// <summary>
/// Counts, per repository, the change jobs created in the last <see cref="LeadOptions.KnownProjectDays"/> days that
/// completed: questions, plan-only jobs and git syncs do not count, nor a job a person later reviewed as wrong.
/// The log is read once, then only what was written since the last read (with a minute of overlap, which is harmless:
/// reading an event twice changes nothing).
/// </summary>
public sealed class ApprovedJobs(IEventStore store, IOptions<CapatazOptions> options, TimeProvider time) : IApprovedJobs
{
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(1);

    private static readonly string[] TypesRead =
        [JobEventTypes.JobCreated, JobEventTypes.JobCompleted, JobEventTypes.JobReviewed];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (string Repo, DateTimeOffset At)> _jobs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _wrong = new(StringComparer.Ordinal);
    private DateTimeOffset? _readUpTo;
    private int _days;

    public async Task<int> CountAsync(string repoPath, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var days = Math.Max(1, options.Value.Lead.KnownProjectDays);
        var from = now.AddDays(-days);
        var repo = ArmStatistics.RepoKey(repoPath);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A longer window than the one read needs the older events too.
            if (_readUpTo is null || days > _days)
            {
                _jobs.Clear();
                _completed.Clear();
                _wrong.Clear();
                _readUpTo = from;
                _days = days;
            }

            var events = await store.ReadByTypesAsync(TypesRead, _readUpTo.Value - Overlap, DateTimeOffset.MaxValue, ct)
                .ConfigureAwait(false);
            foreach (var e in events)
            {
                Apply(e);
                if (e.OccurredAt > _readUpTo)
                    _readUpTo = e.OccurredAt;
            }

            var count = 0;
            List<string>? expired = null;
            foreach (var (id, job) in _jobs)
            {
                if (job.At < from)
                    (expired ??= []).Add(id);
                else if (job.Repo == repo && _completed.Contains(id) && !_wrong.Contains(id))
                    count++;
            }
            foreach (var id in expired ?? [])
            {
                _jobs.Remove(id);
                _completed.Remove(id);
                _wrong.Remove(id);
            }
            return count;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Apply(TaskEvent e)
    {
        switch (e.Type)
        {
            case JobEventTypes.JobCreated:
                var job = e.GetPayload<JobCreated>();
                if (!job.Question && !job.PlanOnly && job.GitSync is null)
                    _jobs[e.TaskId] = (ArmStatistics.RepoKey(job.RepoPath), e.OccurredAt);
                break;
            case JobEventTypes.JobCompleted:
                _completed.Add(e.TaskId);
                break;
            case JobEventTypes.JobReviewed:
                // The latest review replaces the earlier ones; events are read in order.
                if (e.GetPayload<JobReviewed>().Verdict == ReviewVerdicts.Wrong)
                    _wrong.Add(e.TaskId);
                else
                    _wrong.Remove(e.TaskId);
                break;
        }
    }
}
