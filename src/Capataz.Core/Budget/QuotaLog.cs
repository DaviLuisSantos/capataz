using System.Collections.Concurrent;
using Capataz.Core.Events;
using Capataz.Core.Persistence;

namespace Capataz.Core.Budget;

/// <summary>One window of a subscription as it was read.</summary>
public sealed record QuotaWindowRead(string Kind, string? Scope, double UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>A reading of a subscription's usage, kept so that pace and unused quota can be computed later.</summary>
public sealed record QuotaRead(string Source, IReadOnlyList<QuotaWindowRead> Windows, DateTimeOffset FetchedAt);

/// <summary>
/// Writes each new reading of a subscription's usage to the event log (stream <see cref="StreamId"/>). It never asks for
/// a reading itself: it records the ones the router already uses, once per fetch. A failure to write is ignored.
/// </summary>
public sealed class QuotaLog(IEventStore store)
{
    public const string StreamId = "quota";

    private readonly ConcurrentDictionary<string, DateTimeOffset> _written = new(StringComparer.OrdinalIgnoreCase);

    public async Task RecordAsync(string source, ClaudeUsageStatus? status, CancellationToken ct = default)
    {
        if (status is null || status.Error is not null || status.Windows.Count == 0)
            return;
        if (_written.TryGetValue(source, out var last) && last >= status.FetchedAt)
            return;
        _written[source] = status.FetchedAt;

        try
        {
            var windows = status.Windows
                .Select(w => new QuotaWindowRead(w.Kind, w.Scope, w.UsedPercent, w.ResetsAt))
                .ToList();
            await store.AppendAsync(StreamId, EventTypes.QuotaRead, new QuotaRead(source, windows, status.FetchedAt), ct)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The reading is still used; only its history is lost.
        }
    }
}
