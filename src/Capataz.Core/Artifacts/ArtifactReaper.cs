using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Artifacts;

/// <summary>
/// Removes the artifacts that are no longer to be kept: those of discarded jobs, those past the age of their role and,
/// while the store is over its quota, the oldest previews and then the oldest intermediate files.
/// </summary>
public sealed class ArtifactReaper(ArtifactStore store, IEventStore events, DataPaths paths,
    IOptions<CapatazOptions> options, TimeProvider time)
{
    private sealed record Live(string JobId, ArtifactStored Artifact, DateTimeOffset StoredAt);

    /// <summary>Returns how many artifacts were removed.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        // Nothing was ever stored: no need to read the log.
        if (!Directory.Exists(paths.ArtifactsDirectory))
            return 0;

        var log = await events.ReadByTypesAsync(
            [JobEventTypes.ArtifactStored, JobEventTypes.ArtifactPruned, JobEventTypes.JobDiscarded],
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);

        var pruned = log
            .Where(e => e.Type == JobEventTypes.ArtifactPruned)
            .Select(e => e.GetPayload<ArtifactPruned>().Id)
            .ToHashSet(StringComparer.Ordinal);
        var discarded = log
            .Where(e => e.Type == JobEventTypes.JobDiscarded)
            .Select(e => e.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var live = log
            .Where(e => e.Type == JobEventTypes.ArtifactStored)
            .Select(e => new Live(e.TaskId, e.GetPayload<ArtifactStored>(), e.OccurredAt))
            .Where(a => !pruned.Contains(a.Artifact.Id))
            .OrderBy(a => a.StoredAt)
            .ToList();

        var limits = options.Value.Artifacts;
        var now = time.GetUtcNow();
        var removed = 0;
        var kept = new List<Live>();

        foreach (var item in live)
        {
            var days = item.Artifact.Role switch
            {
                ArtifactRoles.Intermediate => limits.KeepIntermediateDays,
                ArtifactRoles.Preview => limits.KeepPreviewDays,
                _ => limits.KeepFinalDays,
            };

            if (discarded.Contains(item.JobId))
                await RemoveAsync(item, "discarded").ConfigureAwait(false);
            else if (days > 0 && now - item.StoredAt > TimeSpan.FromDays(days))
                await RemoveAsync(item, "expired").ConfigureAwait(false);
            else
                kept.Add(item);
        }

        if (limits.MaxTotalGb <= 0)
            return removed;

        // What is on disk: each content counts once, and is freed with its last artifact.
        var blobs = kept
            .GroupBy(a => a.Artifact.Sha256, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (Users: g.Count(), g.First().Artifact.Size), StringComparer.Ordinal);
        var total = blobs.Values.Sum(b => b.Size);
        var max = limits.MaxTotalGb * 1024L * 1024L * 1024L;

        foreach (var item in kept.Where(a => a.Artifact.Role == ArtifactRoles.Preview)
                     .Concat(kept.Where(a => a.Artifact.Role == ArtifactRoles.Intermediate)))
        {
            if (total <= max)
                break;

            await RemoveAsync(item, "quota").ConfigureAwait(false);
            var blob = blobs[item.Artifact.Sha256];
            blobs[item.Artifact.Sha256] = (blob.Users - 1, blob.Size);
            if (blob.Users == 1)
                total -= blob.Size;
        }

        return removed;

        async Task RemoveAsync(Live item, string reason)
        {
            ct.ThrowIfCancellationRequested();
            await store.PruneAsync(item.JobId, item.Artifact, reason, ct).ConfigureAwait(false);
            removed++;
        }
    }
}
