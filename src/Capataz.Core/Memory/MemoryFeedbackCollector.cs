using System.Globalization;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;

namespace Capataz.Core.Memory;

/// <summary>
/// Applies to the repo memories what the workers of a job said about the ones they were given (the MEMORY line of their
/// final messages) and records it as <c>memory.feedback</c>.
/// </summary>
public sealed class MemoryFeedbackCollector(IEventStore store, IRepoMemoryStore memory, TimeProvider time)
{
    /// <summary>
    /// Counts one vote per memory and job ("wrong" wins), only on memories the job was given. Does nothing when the job
    /// was already collected since it last finished.
    /// </summary>
    public async Task CollectAsync(string jobId, CancellationToken ct)
    {
        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);

        var injected = new HashSet<string>(StringComparer.Ordinal);
        // Voted before the job was resumed: that vote stands.
        var counted = new HashSet<string>(StringComparer.Ordinal);
        var said = new Dictionary<string, bool>(StringComparer.Ordinal);
        var collected = false;

        foreach (var e in events)
        {
            switch (e.Type)
            {
                case JobEventTypes.JobCompleted or JobEventTypes.JobFailed or JobEventTypes.JobCancelled:
                    collected = false;
                    break;
                case JobEventTypes.MemoryInjected:
                    var given = e.GetPayload<MemoryInjected>();
                    if (!given.HeldOut)
                        injected.UnionWith(given.Items.Select(item => item.Id));
                    break;
                case JobEventTypes.MemoryFeedback:
                    collected = true;
                    counted.UnionWith(e.GetPayload<MemoryFeedback>().Votes.Select(vote => vote.Id));
                    break;
                case EventTypes.WorkerFinished:
                    var report = WorkerStatus.Parse(e.GetPayload<WorkerFinished>().FinalMessage);
                    foreach (var vote in report.MemoryVotes ?? [])
                        said[vote.Id] = vote.Useful && said.GetValueOrDefault(vote.Id, true);
                    break;
            }
        }

        if (collected)
            return;

        var now = time.GetUtcNow();
        var votes = new List<MemoryVote>();
        foreach (var (id, useful) in said)
        {
            // Only memories ("m12") take votes; an episode ("e:...") has nothing to renew or reject.
            if (!injected.Contains(id) || counted.Contains(id) || !id.StartsWith('m')
                || !long.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                continue;
            await memory.FeedbackAsync(number, useful, now, ct).ConfigureAwait(false);
            votes.Add(new MemoryVote(id, useful));
        }

        if (votes.Count > 0)
            await store.AppendAsync(jobId, JobEventTypes.MemoryFeedback,
                new MemoryFeedback(votes), new EventScope(jobId, null), ct).ConfigureAwait(false);
    }
}
