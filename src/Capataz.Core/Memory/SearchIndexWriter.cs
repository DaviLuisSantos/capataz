using Capataz.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Core.Memory;

/// <summary>
/// Writes the full-text tables search_text and search_trigram, which EF does not map. It uses the connection and the
/// current transaction of the context it receives, so the caller decides what is atomic.
/// </summary>
public static class SearchIndexWriter
{
    /// <summary>Indexes <paramref name="body"/> under (source, refId), replacing what was there.</summary>
    public static async Task ReplaceAsync(CapatazDbContext db, string source, string refId, string body, CancellationToken ct)
    {
        await RemoveAsync(db, source, refId, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO search_text (source, ref, body) VALUES ({source}, {refId}, {body})", ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO search_trigram (source, ref, body) VALUES ({source}, {refId}, {body})", ct).ConfigureAwait(false);
    }

    public static async Task RemoveAsync(CapatazDbContext db, string source, string refId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM search_text WHERE source = {source} AND ref = {refId}", ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM search_trigram WHERE source = {source} AND ref = {refId}", ct).ConfigureAwait(false);
    }
}
