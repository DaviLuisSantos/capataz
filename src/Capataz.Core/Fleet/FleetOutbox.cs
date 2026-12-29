using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Fleet;

/// <summary>Reads the local log in id order and makes the batches the central installation gets.</summary>
public sealed class FleetOutbox(IDbContextFactory<CapatazDbContext> factory, RepoFingerprint repos)
{
    /// <summary>Events read for one batch; those that are not sent count too.</summary>
    public const int BatchSize = 500;

    /// <summary>
    /// Where to go on from: <paramref name="cursor"/>, or the start when the event it names is not in the local log any more.
    /// </summary>
    public async Task<FleetCursor> ResumeAsync(FleetCursor cursor, CancellationToken ct)
    {
        if (cursor.Id == 0)
            return FleetCursor.Start;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Events.AsNoTracking().Where(x => x.Id == cursor.Id)
            .Select(x => new { x.TaskId, x.Seq }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return row is not null && Key(row.TaskId, row.Seq) == cursor.Key ? cursor : FleetCursor.Start;
    }

    /// <summary>The next batch after <paramref name="cursor"/>; null when there is nothing new.</summary>
    public async Task<FleetBatch?> NextAsync(Installation from, FleetCursor cursor, CancellationToken ct)
    {
        List<EventRecord> rows;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
            rows = await db.Events.AsNoTracking().Where(x => x.Id > cursor.Id).OrderBy(x => x.Id).Take(BatchSize)
                .ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
            return null;

        var events = new List<FleetEvent>();
        foreach (var row in rows.Where(r => FleetReducer.Types.Contains(r.Type)))
        {
            try
            {
                using var payload = JsonDocument.Parse(row.Payload);
                var e = new TaskEvent(row.Id, row.TaskId, row.Seq, row.Type, row.OccurredAt, payload.RootElement, row.JobId, row.SubtaskId);
                var repo = e.Type == JobEventTypes.JobCreated
                    ? await repos.OfAsync(e.GetPayload<JobCreated>().RepoPath, ct).ConfigureAwait(false)
                    : "";
                if (new FleetReducer(_ => repo).Reduce(e) is { } reduced)
                    events.Add(reduced);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or ArgumentException)
            {
                // An event of an old version that is not read any more: the statistics here cannot use it either.
            }
        }
        return new FleetBatch(from, new FleetCursor(rows[^1].Id, Key(rows[^1].TaskId, rows[^1].Seq)), events);
    }

    private static string Key(string taskId, int seq) => $"{taskId}#{seq}";
}
